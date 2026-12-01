using System.Diagnostics;
using Vintagestory.API.Common;
using Vintagestory.GameContent;

namespace VintageHorizons.Render;

/// <summary>World-anchored weather samples. The render thread gathers map inputs in a bounded
/// slice, then a worker evaluates precipitation. Each completed field owns its data.</summary>
internal sealed class FarRainTable
{
    internal const int TileBlocks = 50;
    internal const int DefaultReachBlocks = FarClouds.MaxReachBlocks;
    internal static int ClampReach(int blocks) => Math.Clamp(blocks, 0, DefaultReachBlocks);
    internal const long RefreshMs = 3000;
    internal const float DropletCutoff = 0.02f;
    internal const float DefaultSnowThreshold = 4f;
    const double MaxCalendarDrift = 0.025; // game days, catches clock jumps before reusing stale weather
    const int MaxInputsPerFrame = 768;
    static readonly long CaptureBudget = Math.Max(1, Stopwatch.Frequency / 2000); // 0.5 ms

    internal enum HeightSource : byte { SeaLevel, CachedTerrain, VanillaRainMap }
    internal enum ClimateSource : byte { Estimated, ClimateField, VanillaMap }
    internal enum PrecipitationCode : byte { Dry = 0, Hail = 64, Snow = 128, Rain = 255 }

    internal readonly record struct Input(int Y, HeightSource Height, ClimateSource Climate,
        float Temperature, float Rainfall, EnumPrecipitationType Type, float SnowThreshold,
        bool TypeKnown);

    /// <param name="Temperature">The cell's temperature in degrees at its sample height, as the
    /// game's climate gives it; distant lightning needs a thunderstorm's minimum (dev.82).</param>
    /// <param name="Rainfall">The cell's climate rainfall, 0-1, which the game's weather events weigh.</param>
    internal readonly record struct Cell(float Amount, float Cloudiness, int Y,
        HeightSource Height, ClimateSource Climate, EnumPrecipitationType Type, bool TypeKnown,
        float Temperature = 0f, float Rainfall = 0f)
    {
        internal PrecipitationCode VisualType => Amount > DropletCutoff ? Type switch
        {
            EnumPrecipitationType.Rain => PrecipitationCode.Rain,
            EnumPrecipitationType.Snow => PrecipitationCode.Snow,
            EnumPrecipitationType.Hail => PrecipitationCode.Hail,
            _ => PrecipitationCode.Dry
        } : PrecipitationCode.Dry;

        internal bool DrawsRain => VisualType == PrecipitationCode.Rain;
    }

    internal readonly record struct Grid(int Width, int OriginTileX, int OriginTileZ)
    {
        internal static Grid Around(double x, double z, int width) =>
            new(width, TileOf(x) - width / 2, TileOf(z) - width / 2);

        internal bool StillCovers(Grid desired) =>
            Width == desired.Width
            && Math.Abs(OriginTileX - desired.OriginTileX) < Math.Max(2, Width / 4)
            && Math.Abs(OriginTileZ - desired.OriginTileZ) < Math.Max(2, Width / 4);

        internal (int X, int Z) Centre(int index) =>
            ((OriginTileX + index % Width) * TileBlocks + TileBlocks / 2,
             (OriginTileZ + index / Width) * TileBlocks + TileBlocks / 2);

        internal int IndexAt(double x, double z)
        {
            int i = TileOf(x) - OriginTileX;
            int j = TileOf(z) - OriginTileZ;
            return (uint)i < Width && (uint)j < Width ? j * Width + i : -1;
        }

        static int TileOf(double block) => (int)Math.Floor(block / TileBlocks);
    }

    internal readonly record struct WeatherRevision(float? Override, double Offset)
    {
        internal static WeatherRevision Read(WeatherSystemBase weather) =>
            new(weather.OverridePrecipitation, weather.RainCloudDaysOffset);
    }

    internal sealed class Result
    {
        readonly Cell[] cells;
        readonly byte[] texels;
        readonly ulong[] precipitationCells;
        internal readonly Grid Grid;
        internal readonly long Epoch, SampledMs;
        internal readonly double TotalDays;
        internal readonly WeatherRevision Weather;
        internal readonly int RainyTiles;
        internal readonly int PrecipitatingTiles;
        internal readonly int PrecipitatingGroups;
        internal readonly int TotalGroups;
        internal readonly double BuildMs;
        internal ReadOnlySpan<byte> Texels => texels;

        internal const int GroupTiles = 8;

        internal Result(Grid grid, long epoch, long sampledMs, double days, WeatherRevision weather,
            Cell[] cells, byte[] texels, int rainyTiles, int precipitatingTiles, long started)
        {
            Grid = grid;
            Epoch = epoch;
            SampledMs = sampledMs;
            TotalDays = days;
            Weather = weather;
            this.cells = cells;
            this.texels = texels;
            RainyTiles = rainyTiles;
            PrecipitatingTiles = precipitatingTiles;
            int width = grid.Width;
            int groupWidth = (width + GroupTiles - 1) / GroupTiles;
            TotalGroups = groupWidth * groupWidth;
            int wetGroups = 0;
            precipitationCells = precipitatingTiles == 0 ? [] : new ulong[(cells.Length + 63) / 64];
            if (precipitatingTiles != 0 && width > 0)
            {
                int groupWords = (TotalGroups + 63) / 64;
                Span<ulong> seenGroups = groupWords <= 64
                    ? stackalloc ulong[groupWords]
                    : new ulong[groupWords];
                seenGroups.Clear();
                for (int i = 0; i < cells.Length; i++)
                {
                    if (texels[2 * i + 1] == (byte)PrecipitationCode.Dry) continue;
                    precipitationCells[i >> 6] |= 1UL << (i & 63);
                    int gx = (i % width) / GroupTiles;
                    int gz = (i / width) / GroupTiles;
                    int g = gz * groupWidth + gx;
                    ulong bit = 1UL << (g & 63);
                    ref ulong word = ref seenGroups[g >> 6];
                    if ((word & bit) == 0)
                    {
                        word |= bit;
                        wetGroups++;
                    }
                }
            }
            PrecipitatingGroups = wetGroups;
            BuildMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }

        internal bool HasPrecipitationWithin(double cameraX, double cameraZ, int reachBlocks)
        {
            if (precipitationCells.Length == 0 || reachBlocks <= 0) return false;

            // The shader measures reach in camera-relative floats. Include a small margin
            // and each tile's full area, since an edge can be in range before its centre.
            double radius = (reachBlocks + 0.0625) / TileBlocks;
            double x = cameraX / TileBlocks - Grid.OriginTileX;
            double z = cameraZ / TileBlocks - Grid.OriginTileZ;
            int width = Grid.Width;
            if (x + radius < 0 || z + radius < 0 || x - radius > width || z - radius > width)
                return false;

            int firstRow = Math.Max(0, (int)Math.Floor(z - radius));
            int lastRow = Math.Min(width - 1, (int)Math.Floor(z + radius));
            double radiusSquared = radius * radius;
            for (int row = firstRow; row <= lastRow; row++)
            {
                double rowDistance = Math.Max(0, Math.Max(row - z, z - (row + 1)));
                double halfWidth = Math.Sqrt(Math.Max(0, radiusSquared - rowDistance * rowDistance));
                int first = Math.Max(0, (int)Math.Floor(x - halfWidth));
                int last = Math.Min(width - 1, (int)Math.Floor(x + halfWidth));
                int rowStart = row * width;
                if (first <= last && AnyPrecipitationCells(rowStart + first, rowStart + last))
                    return true;
            }
            return false;
        }

        bool AnyPrecipitationCells(int first, int last)
        {
            int firstWord = first >> 6, lastWord = last >> 6;
            ulong from = ulong.MaxValue << (first & 63);
            ulong through = ulong.MaxValue >> (63 - (last & 63));
            if (firstWord == lastWord) return (precipitationCells[firstWord] & from & through) != 0;
            if ((precipitationCells[firstWord] & from) != 0 || (precipitationCells[lastWord] & through) != 0)
                return true;
            for (int i = firstWord + 1; i < lastWord; i++)
                if (precipitationCells[i] != 0) return true;
            return false;
        }

        internal bool TryAt(double x, double z, out Cell cell, out (int X, int Z) centre)
        {
            int index = Grid.IndexAt(x, z);
            cell = index < 0 ? default : cells[index];
            centre = index < 0 ? default : Grid.Centre(index);
            return index >= 0;
        }

        internal float AmountAt(double x, double z)
        {
            int index = Grid.IndexAt(x, z);
            return index < 0 ? 0f : cells[index].Amount;
        }

        internal bool IsCurrent(Grid desired, long epoch, WeatherRevision weather, double days) =>
            Epoch == epoch && Grid.StillCovers(desired) && Weather == weather
            && Math.Abs(days - TotalDays) <= MaxCalendarDrift;
    }

    sealed class Capture(Grid grid, long epoch)
    {
        internal readonly Grid Grid = grid;
        internal readonly long Epoch = epoch;
        internal readonly Input[] Cells = new Input[grid.Width * grid.Width];
        internal int Next;
    }

    Capture? capture;
    Task<Result>? running;
    Result? latest;
    long? lastStartMs;
    WeatherRevision lastWeather;

    internal Result? Latest => Volatile.Read(ref latest);

    /// <summary>Owning thread only. One input gathering slice or one finished result per call.</summary>
    internal void Update(long nowMs, long epoch, Grid desired, WeatherSystemBase weather,
        CloudClimateSnapshot? climate, double days, int seaLevel, System.Func<int, int, Input> readInput)
    {
        WeatherRevision revision = WeatherRevision.Read(weather);
        if (Latest is { } previous && !previous.IsCurrent(desired, epoch, revision, days))
            Volatile.Write(ref latest, null);
        if (running is { } task)
        {
            if (!task.IsCompleted) return;
            running = null;
            Result result = task.GetAwaiter().GetResult();
            if (result.IsCurrent(desired, epoch, revision, days))
                Volatile.Write(ref latest, result);
            else
                lastStartMs = null;
            return;
        }

        if (capture is { } inProgress && (inProgress.Epoch != epoch || !inProgress.Grid.StillCovers(desired)))
        {
            capture = null;
            lastStartMs = null;
        }
        if (capture == null && Latest != null && lastWeather == revision && !Due(nowMs, lastStartMs)) return;
        if (desired.Width < 2) return;

        if (capture == null)
        {
            capture = new Capture(desired, epoch);
            lastStartMs = nowMs;
        }
        Capture batch = capture;
        long started = Stopwatch.GetTimestamp();
        int stop = Math.Min(batch.Next + MaxInputsPerFrame, batch.Cells.Length);
        while (batch.Next < stop)
        {
            (int x, int z) = batch.Grid.Centre(batch.Next);
            batch.Cells[batch.Next++] = readInput(x, z);
            if (Stopwatch.GetTimestamp() - started >= CaptureBudget) break;
        }
        if (batch.Next < batch.Cells.Length) return;

        capture = null;
        lastWeather = revision;
        running = Task.Run(() => Build(batch.Grid, batch.Epoch, nowMs, days, revision, batch.Cells,
            climate, seaLevel, weather));
    }

    internal static Result Build(Grid grid, long epoch, long nowMs, double days, WeatherRevision revision,
        Input[] inputs, CloudClimateSnapshot? climate, int seaLevel, WeatherSystemBase weather)
    {
        long started = Stopwatch.GetTimestamp();
        var cells = new Cell[inputs.Length];
        var texels = new byte[cells.Length * 2];
        int rainy = 0, precipitating = 0;
        var scratch = new ClimateCondition();
        for (int i = 0; i < cells.Length; i++)
        {
            Input input = inputs[i];
            (int x, int z) = grid.Centre(i);
            if (input.Climate != ClimateSource.VanillaMap)
            {
                float rawTemperature = Climate.DescaleTemperature(10f), rawRainfall = 0.6f * 255;
                bool known = false;
                climate?.At(x, z, out rawTemperature, out rawRainfall, out known);
                input = input with
                {
                    Climate = known ? ClimateSource.ClimateField : ClimateSource.Estimated,
                    Temperature = Climate.GetScaledAdjustedTemperatureFloatClient((int)rawTemperature, input.Y - seaLevel),
                    Rainfall = FarWeatherPick.GameRainfall(rawRainfall, input.Y)
                };
            }
            float cloudiness = revision.Override is float forced
                ? forced + 0.5f
                : FarWeatherPick.RainCloudness(weather, scratch, input.Rainfall, x, z, days);
            cells[i] = CreateCell(input, cloudiness);
            texels[2 * i] = (byte)Math.Clamp((int)MathF.Round(cells[i].Amount * 255f), 0, 255);
            PrecipitationCode code = cells[i].VisualType;
            texels[2 * i + 1] = (byte)code;
            if (code == PrecipitationCode.Rain) rainy++;
            if (code != PrecipitationCode.Dry) precipitating++;
        }
        return new Result(grid, epoch, nowMs, days, revision, cells, texels, rainy, precipitating, started);
    }

    internal static Cell CreateCell(Input input, float cloudiness) =>
        new(Precipitation(cloudiness), Math.Clamp(cloudiness, 0f, 1f), input.Y, input.Height, input.Climate,
            ResolveType(input.Type, input.Temperature, input.SnowThreshold), input.TypeKnown,
            input.Temperature, input.Rainfall);

    internal static EnumPrecipitationType ResolveType(EnumPrecipitationType type, float temperature, float snowThreshold) =>
        type != EnumPrecipitationType.Auto ? type
        : temperature < snowThreshold ? EnumPrecipitationType.Snow : EnumPrecipitationType.Rain;

    internal static float PlayerAmount(float precipitation, double playerY, int seaLevel) =>
        Math.Max(0f, precipitation - (float)Math.Max(0, (playerY - seaLevel - 5000) / 10000));

    internal static bool Due(long nowMs, long? lastStartMs) =>
        lastStartMs is not long last || nowMs - last >= RefreshMs;

    internal void Reset()
    {
        capture = null;
        lastStartMs = null;
        // A job owns its arrays. Its old result has no route back into a disposed renderer.
        running = null;
        Volatile.Write(ref latest, null);
    }

    internal static float Precipitation(float rainCloudness) => Math.Clamp(rainCloudness - 0.5f, 0f, 1f);
}
