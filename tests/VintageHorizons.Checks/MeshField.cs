using System.Diagnostics;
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
/// </summary>
public static class MeshField
{
    sealed class Options
    {
        public string? Cache;
        public int? Level;
        public int Limit = 256;
        public int Workers = Math.Clamp(Environment.ProcessorCount - 4, 1, 4);
        public int Warmup = 16;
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

        string copy = CopyForReading(source);
        string tempDir = Path.GetDirectoryName(copy)!;
        try
        {
            List<PreparedRow> rows = LoadRows(copy, opt.Level, opt.Limit);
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

            Console.WriteLine($"meshfield: loaded {rows.Count} rows (workers={opt.Workers}, warmup={opt.Warmup}, diff={opt.Diff})");

            // Warm-up (untimed)
            int warm = Math.Min(opt.Warmup, rows.Count);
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

    static List<PreparedRow> LoadRows(string dbPath, int? levelFilter, int limit)
    {
        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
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

    static string CopyForReading(string cache)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vh-meshfield-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string copy = Path.Combine(dir, Path.GetFileName(cache));
        File.Copy(cache, copy);
        foreach (string side in new[] { "-wal", "-shm" })
        {
            if (File.Exists(cache + side)) File.Copy(cache + side, copy + side);
        }
        return copy;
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
                case "--workers": o.Workers = Math.Max(1, int.Parse(Next(args, ref i))); break;
                case "--warmup": o.Warmup = Math.Max(0, int.Parse(Next(args, ref i))); break;
                case "--diff": o.Diff = true; break;
                case "--print-digests": o.PrintDigests = true; break;
                case "--write-digests": o.WriteDigestsPath = Next(args, ref i); break;
                case "--check-digests": o.CheckDigestsPath = Next(args, ref i); break;
            }
        }
        return o;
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
