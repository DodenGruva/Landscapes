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

    internal readonly record struct Cell(float Amount, float Cloudiness, int Y,
        HeightSource Height, ClimateSource Climate, EnumPrecipitationType Type, bool TypeKnown)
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
        internal readonly Grid Grid;
        internal readonly long Epoch, SampledMs;
        internal readonly double TotalDays;
        internal readonly WeatherRevision Weather;
        internal readonly int RainyTiles;
        internal readonly int PrecipitatingTiles;
        internal readonly double BuildMs;
        internal ReadOnlySpan<byte> Texels => texels;

        internal Result(Grid grid, long epoch, long sampledMs, double days, WeatherRevision weather,
            Cell[] cells, byte[] texels, int rainyTiles, int precipitatingTiles, double buildMs)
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
            BuildMs = buildMs;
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
        return new Result(grid, epoch, nowMs, days, revision, cells, texels, rainy, precipitating,
            Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }

    internal static Cell CreateCell(Input input, float cloudiness) =>
        new(Precipitation(cloudiness), Math.Clamp(cloudiness, 0f, 1f), input.Y, input.Height, input.Climate,
            ResolveType(input.Type, input.Temperature, input.SnowThreshold), input.TypeKnown);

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
