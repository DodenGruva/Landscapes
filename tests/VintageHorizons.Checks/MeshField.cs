using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace VintageHorizons.Checks;

/// <summary>
/// Opt-in offline benchmark and differential verifier over a real client cache database
/// (invoked via <c>meshfield</c>, matching <see cref="CaveField"/> and <see cref="SlabField"/>).
///
/// Copies the database to a temporary directory before opening so a real player cache is never
/// written to. Selects rows in deterministic <c>(level, sx, sz)</c> order, separates warm-up
/// from measured runs, keeps differential comparison copies outside timed loops, and reports
/// per-level wall time, CPU time, cave-cull time, and mesher time.
/// A pose selects the cold startup probe with a separate preparation and digest phase.
/// </summary>
public static class MeshField
{
    sealed class Options
    {
        public string? Cache;
        public int? Level;
        public int? Limit;
        public (double X, double Z)? Pose;
        public double Range = 32768;
        public int[]? Thresholds;
        public int? WorkerOverride;
        public int Workers => WorkerOverride ?? (Pose.HasValue ? 6 : Math.Clamp(Environment.ProcessorCount - 4, 1, 4));
        public bool StartupSim;
        public int? Warmup;
        public bool Diff;
        public bool PrintDigests;
        public string? WriteDigestsPath;
        public string? CheckDigestsPath;
    }

    sealed class PreparedRow
    {
        public required long Key;
        public required int Level;
        public required SectionSnapshot Self;
        public required SectionSnapshot?[] Neighbors;
    }

    public static int Run(string[] args)
    {
        Options opt = Parse(args);
        if (opt.Pose.HasValue)
        {
            if (opt.Diff || opt.WriteDigestsPath != null || opt.CheckDigestsPath != null)
            {
                Console.Error.WriteLine("meshfield: --pose produces a combined digest. Run --diff, --write-digests or --check-digests separately.");
                return 2;
            }
            if (opt.Warmup.HasValue || opt.Level.HasValue || opt.Limit.HasValue)
            {
                Console.Error.WriteLine("meshfield: --pose cannot be combined with --warmup, --level or --limit.");
                return 2;
            }
        }
        if (opt.PrintDigests)
        {
            LoadingDifferentialChecks.PrintCorpusDigests();
            return 0;
        }

        string? source = opt.Cache;
        if (string.IsNullOrWhiteSpace(source))
        {
            Console.WriteLine("Usage: meshfield --cache <path-to-client.db> [--level N] [--limit N] [--workers N] [--warmup N] [--diff] [--write-digests FILE] [--check-digests FILE]");
            Console.WriteLine("       meshfield --print-digests");
            Console.WriteLine("       meshfield --cache <closed-client.db> --pose x,z [--range R] [--thresholds t1,t2,t3,t4,t5,t6] [--workers N] [--startup-sim] [--copy-cache (default)]");
            return 2;
        }
        if (!File.Exists(source))
        {
            Console.Error.WriteLine($"meshfield: cache file not found: {source}");
            return 2;
        }
        if (opt.WriteDigestsPath != null)
        {
            if (string.Equals(Path.GetFullPath(opt.WriteDigestsPath), Path.GetFullPath(source),
                StringComparison.OrdinalIgnoreCase) || File.Exists(opt.WriteDigestsPath))
            {
                Console.Error.WriteLine($"meshfield: refusing to overwrite existing file with --write-digests: {opt.WriteDigestsPath}");
                return 2;
            }
        }

        if (opt.Pose.HasValue) return RunStartupProbe(source, opt);

        string tempDir = Directory.CreateTempSubdirectory("vh-meshfield-").FullName;
        try
        {
            string copy = CopyForReading(source, tempDir);
            List<PreparedRow> rows = LoadRows(copy, opt.Level, opt.Limit ?? 256);
            if (rows.Count == 0)
            {
                if (opt.CheckDigestsPath != null || opt.WriteDigestsPath != null || opt.Diff)
                {
                    Console.Error.WriteLine("meshfield: no matching sections in cache; cannot verify or write digests for zero rows.");
                    return 1;
                }
                Console.WriteLine("meshfield: no matching sections in cache.");
                return 0;
            }

            int warmup = opt.Warmup ?? 16;
            Console.WriteLine($"meshfield: loaded {rows.Count} rows (workers={opt.Workers}, warmup={warmup}, diff={opt.Diff})");

            // Warm-up (untimed)
            int warm = Math.Min(warmup, rows.Count);
            for (int i = 0; i < warm; i++)
            {
                MeshResult r = LodMesher.BuildMesh(BuildJob(rows[i]), pooledOutput: true);
                r.ReturnPooledArrays();
            }

            // Optional differential check (outside timed loops)
            if (opt.Diff)
            {
                int mismatches = 0;
                foreach (PreparedRow row in rows)
                {
                    LoadingDifferentialChecks.CaveOutcome caveA = LoadingDifferentialChecks.CaptureCaveOutcome(
                        row.Self, row.Neighbors, row.Level, LodCaveCull.DefaultReach, preserveSurfaceSight: true, borrowRebuild: false);
                    LoadingDifferentialChecks.CaveOutcome caveB = LoadingDifferentialChecks.CaptureCaveOutcome(
                        row.Self, row.Neighbors, row.Level, LodCaveCull.DefaultReach, preserveSurfaceSight: true, borrowRebuild: true);
                    if (!LoadingDifferentialChecks.CompareCaveOutcomes(caveA, caveB, out string? caveDiff))
                    {
                        Console.Error.WriteLine($"DIFF FAIL key={row.Key} L{row.Level}: {caveDiff}");
                        mismatches++;
                        break;
                    }

                    MeshResult unpooled = LodMesher.BuildMesh(BuildJob(row), pooledOutput: false);
                    MeshResult pooled = LodMesher.BuildMesh(BuildJob(row), pooledOutput: true);
                    try
                    {
                        if (!LoadingDifferentialChecks.CompareMeshResults(unpooled, pooled, out string? meshDiff))
                        {
                            Console.Error.WriteLine($"DIFF FAIL key={row.Key} L{row.Level}: {meshDiff}");
                            mismatches++;
                            break;
                        }
                    }
                    finally
                    {
                        pooled.ReturnPooledArrays();
                    }
                }
                if (mismatches > 0) return 1;
                Console.WriteLine($"meshfield: differential verification passed ({rows.Count} rows, 0 mismatches)");
            }

            // Optional per-row digest capture/verification (outside timed loops)
            if (opt.WriteDigestsPath != null || opt.CheckDigestsPath != null)
            {
                Dictionary<long, string>? expected = null;
                if (opt.CheckDigestsPath != null)
                {
                    if (!TryReadDigests(opt.CheckDigestsPath, out expected, out string? readError))
                    {
                        Console.Error.WriteLine($"DIGEST FILE FAIL: {readError}");
                        return 1;
                    }
                }
                var actual = new Dictionary<long, string>(rows.Count);
                var lines = opt.WriteDigestsPath != null ? new List<string>(rows.Count) : null;
                foreach (PreparedRow row in rows)
                {
                    LoadingDifferentialChecks.CaveOutcome cave = LoadingDifferentialChecks.CaptureCaveOutcome(
                        row.Self, row.Neighbors, row.Level, LodCaveCull.DefaultReach, preserveSurfaceSight: true, borrowRebuild: false);
                    MeshResult mesh = LodMesher.BuildMesh(BuildJob(row), pooledOutput: false);
                    string digest = LoadingDifferentialChecks.ComputeDigest(cave, mesh);
                    actual[row.Key] = digest;
                    lines?.Add($"{row.Key}\t{digest}");
                }
                if (lines != null && opt.WriteDigestsPath != null)
                {
                    using var stream = new FileStream(opt.WriteDigestsPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    using var writer = new StreamWriter(stream);
                    foreach (string line in lines) writer.WriteLine(line);
                    Console.WriteLine($"meshfield: wrote {lines.Count} row digests to {opt.WriteDigestsPath}");
                }
                if (expected != null)
                {
                    if (!VerifyDigestSet(expected, actual, out string? verifyError))
                    {
                        Console.Error.WriteLine($"DIGEST FAIL: {verifyError}");
                        return 1;
                    }
                    Console.WriteLine($"meshfield: digest verification passed ({actual.Count} exact rows, 0 mismatches)");
                }
            }

            // Timed per-level breakdown: two separate single-build passes (cave-only vs full mesh)
            // so LodCaveCull.Prepare is never executed twice in the same timed loop.
            foreach (IGrouping<int, PreparedRow> group in rows.GroupBy(r => r.Level).OrderBy(g => g.Key))
            {
                PreparedRow[] levelRows = group.ToArray();
                var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, opt.Workers) };

                long caveWorkerTicks = 0;
                var caveWall = Stopwatch.StartNew();
                Parallel.For(0, levelRows.Length, parallel, i =>
                {
                    PreparedRow row = levelRows[i];
                    long t0 = Stopwatch.GetTimestamp();
                    _ = LodCaveCull.Prepare(row.Self, row.Neighbors, row.Level, LodCaveCull.DefaultReach,
                        preserveSurfaceSight: true, borrowRebuild: true);
                    Interlocked.Add(ref caveWorkerTicks, Stopwatch.GetTimestamp() - t0);
                });
                caveWall.Stop();

                long meshWorkerTicks = 0;
                var meshWall = Stopwatch.StartNew();
                Parallel.For(0, levelRows.Length, parallel, i =>
                {
                    PreparedRow row = levelRows[i];
                    long t0 = Stopwatch.GetTimestamp();
                    MeshResult res = LodMesher.BuildMesh(BuildJob(row), pooledOutput: true);
                    res.ReturnPooledArrays();
                    Interlocked.Add(ref meshWorkerTicks, Stopwatch.GetTimestamp() - t0);
                });
                meshWall.Stop();

                double caveWorkerMs = caveWorkerTicks * 1000.0 / Stopwatch.Frequency;
                double meshWorkerMs = meshWorkerTicks * 1000.0 / Stopwatch.Frequency;
                double wallMs = meshWall.Elapsed.TotalMilliseconds;
                double rate = wallMs > 0 ? levelRows.Length * 1000.0 / wallMs : 0;
                Console.WriteLine(
                    $"  L{group.Key}: {levelRows.Length,4} rows | full wall {wallMs,7:0.0} ms ({rate,6:0.0} sec/s) | " +
                    $"summed worker: cave-only {caveWorkerMs,7:0.0} ms (wall {caveWall.Elapsed.TotalMilliseconds,6:0.0} ms), " +
                    $"full mesh {meshWorkerMs,7:0.0} ms");
            }
            return 0;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    const int StartupSimIntervalMs = 31;
    const int StartupSimDurationMs = 12000;

    static int RunStartupProbe(string source, Options opt)
    {
        long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var prep = Stopwatch.StartNew();
        string tempDir = Directory.CreateTempSubdirectory("vh-meshfield-").FullName;
        MeshJob[] jobs;
        try
        {
            string copy = CopyForReading(source, tempDir);
            jobs = LoadRows(copy, levelFilter: null, limit: 0, startup: opt).Select(BuildJob).ToArray();
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
        Action[]? startupCalls = opt.StartupSim ? CreateStartupCalls() : null;
        prep.Stop();

        var results = new MeshResult?[jobs.Length];
        try
        {
            (double wallMs, double workerCpuMs, int startupCallCount) = BuildStartupMeshes(jobs, results, opt.Workers, startupCalls);
            long totalAllocatedBytes = GC.GetTotalAllocatedBytes(precise: true);

            // Replay cave classification single-threaded after timing to check replay
            // determinism. The mesh bytes cover the timed worker pass.
            int[] byKey = Enumerable.Range(0, jobs.Length).OrderBy(i => jobs[i].Key).ToArray();
            using var combined = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> keyBytes = stackalloc byte[sizeof(long)];
            foreach (int i in byKey)
            {
                MeshResult mesh = results[i]!;
                MeshJob job = jobs[i];
                var cave = LoadingDifferentialChecks.CaptureCaveOutcome(
                    job.Self, job.Neighbors, LodWorld.KeyLevel(job.Key), job.CaveCullReach,
                    preserveSurfaceSight: true, borrowRebuild: true);
                BinaryPrimitives.WriteInt64LittleEndian(keyBytes, mesh.Key);
                combined.AppendData(keyBytes);
                combined.AppendData(Convert.FromHexString(LoadingDifferentialChecks.ComputeDigest(cave, mesh)));
                mesh.ReturnPooledArrays();
                results[i] = null;
            }

            Console.WriteLine($"meshfield startup: runtime={RuntimeInformation.FrameworkDescription}, serverGC={GCSettings.IsServerGC}, " +
                $"processors={Environment.ProcessorCount}, workers={opt.Workers}, sections={jobs.Length}, " +
                $"startupSim={opt.StartupSim}, startupCalls={startupCallCount}");
            Console.WriteLine(FormattableString.Invariant($"meshfield startup: prepMs={prep.Elapsed.TotalMilliseconds:F2}, meshWallMs={wallMs:F2}, workerCpuMs={workerCpuMs:F2}"));
            Console.WriteLine($"meshfield startup: totalAllocatedBytes={totalAllocatedBytes}, probeAllocatedBytes={totalAllocatedBytes - allocatedBefore}");
            Console.WriteLine($"meshfield startup keys: {string.Join(',', byKey.Select(i => jobs[i].Key.ToString(CultureInfo.InvariantCulture)))}");
            Console.WriteLine($"meshfield startup SHA-256: {Convert.ToHexString(combined.GetHashAndReset())}");
            return 0;
        }
        finally
        {
            foreach (MeshResult? result in results) result?.ReturnPooledArrays();
        }
    }

    static (double WallMs, double WorkerCpuMs, int StartupCalls) BuildStartupMeshes(
        MeshJob[] jobs, MeshResult?[] results, int workers, Action[]? startupCalls)
    {
        using var start = new ManualResetEventSlim();
        using var stopSim = new ManualResetEventSlim();
        var threads = new Thread[workers];
        var cpuMs = new double[workers];
        var errors = new Exception?[workers];
        int next = -1;
        for (int i = 0; i < workers; i++)
        {
            int worker = i;
            threads[i] = new Thread(() =>
            {
                start.Wait();
                try
                {
                    double before = CurrentThreadCpuMs();
                    int index;
                    while ((index = Interlocked.Increment(ref next)) < jobs.Length)
                        results[index] = LodMesher.BuildMesh(jobs[index], pooledOutput: true);
                    cpuMs[worker] = CurrentThreadCpuMs() - before;
                }
                catch (Exception ex)
                {
                    errors[worker] = ex;
                }
            }) { IsBackground = true, Name = $"MeshField worker {i + 1}", Priority = ThreadPriority.BelowNormal };
        }

        Exception? simulationError = null;
        int calls = 0;
        Thread? simulation = startupCalls == null ? null : new Thread(() =>
        {
            start.Wait();
            try
            {
                long started = Stopwatch.GetTimestamp();
                foreach (Action call in startupCalls)
                {
                    if (stopSim.IsSet || Stopwatch.GetElapsedTime(started).TotalMilliseconds >= StartupSimDurationMs) break;
                    call();
                    calls++;
                    if (stopSim.Wait(StartupSimIntervalMs)) break;
                }
            }
            catch (Exception ex)
            {
                simulationError = ex;
            }
        }) { IsBackground = true, Name = "MeshField startup simulation" };

        var wall = new Stopwatch();
        int startedWorkers = 0;
        bool simulationStarted = false;
        try
        {
            for (; startedWorkers < threads.Length; startedWorkers++) threads[startedWorkers].Start();
            if (simulation != null)
            {
                simulation.Start();
                simulationStarted = true;
            }
            wall.Start();
        }
        finally
        {
            if (!wall.IsRunning) Interlocked.Exchange(ref next, jobs.Length);
            start.Set();
            for (int i = 0; i < startedWorkers; i++) threads[i].Join();
            wall.Stop();
            stopSim.Set();
            if (simulationStarted) simulation!.Join();
        }

        Exception[] failures = errors.Append(simulationError).OfType<Exception>().ToArray();
        if (failures.Length > 0) throw new AggregateException("MeshField startup probe failed.", failures);
        return (wall.Elapsed.TotalMilliseconds, cpuMs.Sum(), calls);
    }

    static Action[] CreateStartupCalls()
    {
        // CoreCLR excludes DynamicMethod and collectible assemblies from tiering. Emit
        // ordinary static methods and bind delegates without calling them during prep.
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("MeshFieldStartup"), AssemblyBuilderAccess.Run);
        var type = assembly.DefineDynamicModule("Startup").DefineType("StartupCalls");
        int count = (StartupSimDurationMs + StartupSimIntervalMs - 1) / StartupSimIntervalMs;
        for (int i = 0; i < count; i++)
        {
            var method = type.DefineMethod($"Call{i}", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
            method.SetImplementationFlags(MethodImplAttributes.NoInlining);
            method.GetILGenerator().Emit(OpCodes.Ret);
        }
        Type emitted = type.CreateType()!;
        return Enumerable.Range(0, count).Select(i => emitted.GetMethod($"Call{i}")!.CreateDelegate<Action>()).ToArray();
    }

    static double CurrentThreadCpuMs()
    {
        if (OperatingSystem.IsWindows())
        {
            if (!GetThreadTimes(GetCurrentThread(), out _, out _, out long kernel, out long user))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            return (kernel + user) / (double)TimeSpan.TicksPerMillisecond;
        }

        // CLOCK_THREAD_CPUTIME_ID has different values on Darwin and Linux.
        int clockId = OperatingSystem.IsMacOS() ? 16 : 3;
        if (ClockGetTime(clockId, out Timespec time) != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return (long)time.Seconds * 1000.0 + (long)time.Nanoseconds / 1_000_000.0;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Timespec
    {
        public nint Seconds;
        public nint Nanoseconds;
    }

    [DllImport("kernel32.dll")]
    static extern nint GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetThreadTimes(nint thread, out long creation, out long exit, out long kernel, out long user);

    [DllImport("libc", EntryPoint = "clock_gettime", SetLastError = true)]
    static extern int ClockGetTime(int clockId, out Timespec time);

    static MeshJob BuildJob(PreparedRow row) => new()
    {
        Key = row.Key,
        Self = row.Self,
        Neighbors = row.Neighbors,
        AssumedCoveredSides = 0,
        CaveCullReach = LodCaveCull.DefaultReach,
        HalfBlockLevels = 1,
        SurfaceHalfBlocksOnly = true,
        OpaqueOutput = LodGpuGeometryRetention.ClusteredPacked,
    };

    static List<PreparedRow> LoadRows(string dbPath, int? levelFilter, int limit, Options? startup = null)
    {
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = startup == null,
        };
        using var conn = new SqliteConnection(csb.ConnectionString);
        conn.Open();

        var keys = new List<long>();
        using (SqliteCommand listCmd = conn.CreateCommand())
        {
            listCmd.CommandText = levelFilter.HasValue
                ? "SELECT Detail, SX, SZ FROM Section WHERE Detail=@d ORDER BY Detail, SX, SZ"
                : "SELECT Detail, SX, SZ FROM Section ORDER BY Detail, SX, SZ";
            if (levelFilter.HasValue) listCmd.Parameters.AddWithValue("@d", levelFilter.Value);
            using SqliteDataReader reader = listCmd.ExecuteReader();
            while (reader.Read())
            {
                keys.Add(LodWorld.SectionKey(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2)));
                if (limit > 0 && keys.Count >= limit) break;
            }
        }

        if (startup != null) keys = PlanStartupRows(keys, startup);
        HashSet<long>? selectedKeys = startup != null ? keys.ToHashSet() : null;

        using SqliteCommand readCmd = conn.CreateCommand();
        readCmd.CommandText = "SELECT Data FROM Section WHERE Detail=@d AND SX=@x AND SZ=@z";
        readCmd.Parameters.Add("@d", SqliteType.Integer);
        readCmd.Parameters.Add("@x", SqliteType.Integer);
        readCmd.Parameters.Add("@z", SqliteType.Integer);
        readCmd.Prepare();

        var decoder = new LodStore(new CaptureLogger());
        var cache = new Dictionary<long, SectionSnapshot?>();

        SectionSnapshot? GetSnapshot(long key)
        {
            if (selectedKeys != null && !selectedKeys.Contains(key)) return null;
            if (cache.TryGetValue(key, out SectionSnapshot? existing)) return existing;
            readCmd.Parameters["@d"].Value = LodWorld.KeyLevel(key);
            readCmd.Parameters["@x"].Value = LodWorld.KeySx(key);
            readCmd.Parameters["@z"].Value = LodWorld.KeySz(key);
            SectionSnapshot? snap = null;
            if (readCmd.ExecuteScalar() is byte[] blob)
            {
                LodSection? sec = decoder.DeserializeForeign(blob, null);
                if (sec != null) snap = Fixtures.Snap(sec);
            }
            cache[key] = snap;
            return snap;
        }

        var rows = new List<PreparedRow>(keys.Count);
        foreach (long key in keys)
        {
            SectionSnapshot? self = GetSnapshot(key);
            if (self == null) continue;
            var neighbors = new SectionSnapshot?[8];
            neighbors[0] = GetSnapshot(LodWorld.NeighborKey(key, -1, 0));
            neighbors[1] = GetSnapshot(LodWorld.NeighborKey(key, 1, 0));
            neighbors[2] = GetSnapshot(LodWorld.NeighborKey(key, 0, -1));
            neighbors[3] = GetSnapshot(LodWorld.NeighborKey(key, 0, 1));
            neighbors[4] = GetSnapshot(LodWorld.NeighborKey(key, -1, -1));
            neighbors[5] = GetSnapshot(LodWorld.NeighborKey(key, 1, -1));
            neighbors[6] = GetSnapshot(LodWorld.NeighborKey(key, -1, 1));
            neighbors[7] = GetSnapshot(LodWorld.NeighborKey(key, 1, 1));
            rows.Add(new PreparedRow
            {
                Key = key,
                Level = LodWorld.KeyLevel(key),
                Self = self,
                Neighbors = neighbors,
            });
        }
        return rows;
    }

    // Child-process only: applying a probe policy mutates the global LodWorld thresholds.
    static List<long> PlanStartupRows(List<long> keys, Options opt)
    {
        var (x, z) = opt.Pose!.Value;
        double rangeSq = opt.Range * opt.Range;
        var eligible = new List<(long Key, double DistanceSq, int Wave)>();
        int[]? original = opt.Thresholds == null
            ? null
            : LodWorld.GetLevelThresholds() ?? Enumerable.Range(1, LodWorld.MaxLevel)
                .Select(level => (int)Math.Round(LodWorld.ThresholdForLevel(level))).ToArray();
        double originalFirst = LodWorld.DetailDistance;
        // The legacy setter also supports fractional block distances in a doubling sequence.
        bool originalDoubled = original != null && Enumerable.Range(1, LodWorld.MaxLevel)
            .All(level => LodWorld.ThresholdForLevel(level) == originalFirst * (1 << (level - 1)));
        try
        {
            if (opt.Thresholds != null) LodWorld.SetLevelThresholds(opt.Thresholds);
            foreach (long key in keys)
            {
                double distanceSq = LodWorld.NearestDistanceSqTo(key, x, z);
                if (distanceSq > rangeSq) continue;
                int wanted = LodWorld.WantedLevelForSq(distanceSq);
                int level = LodWorld.KeyLevel(key);
                if (level < wanted) continue;
                eligible.Add((key, distanceSq, wanted + (LodWorld.MaxLevel - level)));
            }
        }
        finally
        {
            if (originalDoubled) LodWorld.DetailDistance = originalFirst;
            else if (original != null) LodWorld.SetLevelThresholds(original);
        }

        eligible.Sort((a, b) =>
        {
            int cmp = a.Wave.CompareTo(b.Wave);
            if (cmp != 0) return cmp;
            cmp = a.DistanceSq.CompareTo(b.DistanceSq);
            return cmp != 0 ? cmp : a.Key.CompareTo(b.Key);
        });
        return eligible.Select(row => row.Key).ToList();
    }

    static string CopyForReading(string cache, string dir)
    {
        string copy = Path.Combine(dir, Path.GetFileName(cache));
        CopyFile(cache, copy);
        foreach (string side in new[] { "-wal", "-shm" })
        {
            if (File.Exists(cache + side)) CopyFile(cache + side, copy + side);
        }
        return copy;

        static void CopyFile(string source, string destination)
        {
            File.Copy(source, destination);
            // Windows preserves file attributes on copy. The temporary files must be deletable.
            FileAttributes attributes = File.GetAttributes(destination);
            if ((attributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(destination, attributes & ~FileAttributes.ReadOnly);
        }
    }

    static Options Parse(string[] args)
    {
        var o = new Options();
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--cache": o.Cache = Next(args, ref i); break;
                case "--level": o.Level = int.Parse(Next(args, ref i)); break;
                case "--limit": o.Limit = int.Parse(Next(args, ref i)); break;
                case "--workers": o.WorkerOverride = Math.Max(1, int.Parse(Next(args, ref i))); break;
                case "--warmup": o.Warmup = Math.Max(0, int.Parse(Next(args, ref i))); break;
                case "--diff": o.Diff = true; break;
                case "--print-digests": o.PrintDigests = true; break;
                case "--write-digests": o.WriteDigestsPath = Next(args, ref i); break;
                case "--check-digests": o.CheckDigestsPath = Next(args, ref i); break;
                case "--pose":
                    string[] pose = Next(args, ref i).Split(',');
                    if (pose.Length != 2) throw new ArgumentException("--pose requires x,z");
                    o.Pose = (ParseFinite(pose[0], "--pose"), ParseFinite(pose[1], "--pose"));
                    break;
                case "--range":
                    o.Range = ParseFinite(Next(args, ref i), "--range");
                    if (o.Range < 0 || !double.IsFinite(o.Range * o.Range))
                        throw new ArgumentException("--range requires a non-negative planning radius");
                    break;
                case "--thresholds":
                    string[] thresholds = Next(args, ref i).Split(',');
                    if (thresholds.Length != LodWorld.MaxLevel) throw new ArgumentException("--thresholds requires six distances");
                    o.Thresholds = thresholds.Select(value => int.Parse(value, CultureInfo.InvariantCulture)).ToArray();
                    break;
                case "--startup-sim": o.StartupSim = true; break;
                case "--copy-cache": break; // Both cache modes always copy before opening SQLite.
            }
        }
        return o;
    }

    static double ParseFinite(string value, string flag)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) || !double.IsFinite(number))
            throw new ArgumentException($"{flag} requires finite numbers");
        return number;
    }

    internal static bool TryReadDigests(string path, out Dictionary<long, string> map, out string? error)
    {
        map = new Dictionary<long, string>();
        if (!File.Exists(path))
        {
            error = $"digest file not found: {path}";
            return false;
        }
        return TryParseDigestLines(File.ReadAllLines(path), out map, out error);
    }

    internal static bool TryParseDigestLines(IEnumerable<string> lines, out Dictionary<long, string> map, out string? error)
    {
        map = new Dictionary<long, string>();
        int lineNo = 0;
        foreach (string line in lines)
        {
            lineNo++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            string[] parts = line.Split('\t');
            if (parts.Length != 2 || !long.TryParse(parts[0], out long key) || string.IsNullOrWhiteSpace(parts[1]))
            {
                error = $"malformed digest line {lineNo}";
                return false;
            }
            string digest = parts[1].Trim();
            if (!map.TryAdd(key, digest))
            {
                error = $"duplicate key {key} on line {lineNo}";
                return false;
            }
        }
        if (map.Count == 0)
        {
            error = "digest file is empty";
            return false;
        }
        error = null;
        return true;
    }

    internal static bool VerifyDigestSet(
        IReadOnlyDictionary<long, string> expected,
        IReadOnlyDictionary<long, string> actual,
        out string? error)
    {
        if (expected.Count == 0)
        {
            error = "expected digest set is empty";
            return false;
        }
        if (actual.Count == 0)
        {
            error = "actual digest set is empty";
            return false;
        }
        foreach ((long key, string want) in expected)
        {
            if (!actual.TryGetValue(key, out string? got))
            {
                error = $"missing key {key} in actual set";
                return false;
            }
            if (!string.Equals(want, got, StringComparison.Ordinal))
            {
                error = $"digest mismatch for key {key}: expected {want}, actual {got}";
                return false;
            }
        }
        if (actual.Count != expected.Count)
        {
            foreach (long key in actual.Keys)
            {
                if (!expected.ContainsKey(key))
                {
                    error = $"unexpected extra key {key} in actual set";
                    return false;
                }
            }
        }
        error = null;
        return true;
    }

    static string Next(string[] args, ref int i)
    {
        if (i + 1 >= args.Length) throw new ArgumentException($"missing value after {args[i]}");
        return args[++i];
    }
}
