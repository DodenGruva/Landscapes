using Vintagestory.API.Common;
using Vintagestory.GameContent;

namespace VintageHorizons.Render;

/// <summary>
/// Where it rains or snows over the cloud grid, for rain shafts (0.5.3): one texel per 50-block
/// tile, red the precipitation (0-1, the game's own: rain cloud above half way) and green the share
/// of it that is snow. Worked out on a background thread every <see cref="RefreshMs"/> from the
/// game's rain field (<c>WeatherSystemBase.GetRainCloudness</c>, the same call the game's climate
/// event makes) and the climate the far-clouds snapshot holds, so shafts stand under the same rain
/// fronts the clouds darken for. A world's <c>/weather setprecip</c> applies here as in the game.
///
/// <para>The grid is the world's own: tiles of <see cref="TileBlocks"/> blocks, the texel's world
/// tile index <c>origin + i</c>, values at tile centres, so a linear sampler blends between centres
/// and a shaft's edge is soft. The camera's tile sits in the middle.</para>
///
/// One worker at a time; the main thread starts it, takes its finished table and uploads it, so the
/// one buffer is never written while it is read.
/// </summary>
internal sealed class FarRainTable
{
    internal const int TileBlocks = 50;
    internal const long RefreshMs = 3000;

    /// <summary>The height above sea level a shaft's rain-or-snow is judged at, in blocks.</summary>
    internal const int SnowJudgedAboveSea = 30;

    /// <summary>A finished table: texels RG, row by row, X fastest.</summary>
    internal readonly record struct Result(byte[] Texels, int Width, int OriginTileX, int OriginTileZ,
        int RainyTiles, float Heaviest);

    Task<Result>? running;
    // Null until the first start. Not long.MinValue: "now - MinValue" overflows to a negative
    // number and the table never started (0.5.3-dev.8).
    long? lastStartMs;
    byte[]? buffer;

    /// <summary>The last table taken, for the status line; null before the first.</summary>
    internal Result? Latest { get; private set; }

    internal bool Running => running != null;

    /// <summary>
    /// Main thread: starts a new table when the last has been taken and <see cref="RefreshMs"/> has
    /// passed. False when nothing was started.
    /// </summary>
    internal bool TryStart(long nowMs, WeatherSystemBase weather, CloudClimateSnapshot climate,
        double totalDays, int seaLevel, double cameraX, double cameraZ, int width)
    {
        if (running != null || width < 2 || !Due(nowMs, lastStartMs)) return false;
        lastStartMs = nowMs;
        int originX = FloorDiv((int)Math.Floor(cameraX), TileBlocks) - width / 2;
        int originZ = FloorDiv((int)Math.Floor(cameraZ), TileBlocks) - width / 2;
        if (buffer == null || buffer.Length != width * width * 2) buffer = new byte[width * width * 2];
        byte[] texels = buffer;
        running = Task.Run(() =>
        {
            var scratch = new ClimateCondition();
            ComputeInto(texels, width, originX, originZ,
                (x, z) =>
                {
                    climate.At(x, z, out float temperature, out float rainfall, out _);
                    return (temperature, rainfall);
                },
                (rawRainfall, x, z) => FarWeatherPick.RainCloudness(weather, scratch,
                    FarWeatherPick.GameRainfall(rawRainfall, seaLevel), x, z, totalDays),
                out int rainy, out float heaviest);
            return new Result(texels, width, originX, originZ, rainy, heaviest);
        });
        return true;
    }

    /// <summary>
    /// Main thread: the finished table, once. A worker that failed gives nothing and lets the next
    /// start try again; the exception is handed back for the log.
    /// </summary>
    internal bool TryTake(out Result result, out Exception? failure)
    {
        result = default;
        failure = null;
        Task<Result>? task = running;
        if (task == null || !task.IsCompleted) return false;
        running = null;
        if (task.IsFaulted)
        {
            failure = task.Exception?.GetBaseException();
            return false;
        }
        if (task.IsCanceled) return false;
        result = task.Result;
        Latest = result;
        return true;
    }

    /// <summary>Whether a new table is due: at once the first time, then every <see cref="RefreshMs"/>.</summary>
    internal static bool Due(long nowMs, long? lastStartMs) =>
        lastStartMs is not long last || nowMs - last >= RefreshMs;

    /// <summary>Forget everything: the next start is immediate.</summary>
    internal void Reset()
    {
        lastStartMs = null;
        Latest = null;
    }

    /// <summary>
    /// Fills one table. <paramref name="climateAt"/> gives raw temperature and rainfall (0-255) at a
    /// block; <paramref name="cloudness"/> the game's rain cloudness there from raw rainfall.
    /// </summary>
    internal static void ComputeInto(byte[] texels, int width, int originTileX, int originTileZ,
        System.Func<int, int, (float Temperature, float Rainfall)> climateAt,
        System.Func<float, int, int, float> cloudness,
        out int rainyTiles, out float heaviest)
    {
        rainyTiles = 0;
        heaviest = 0f;
        int at = 0;
        for (int j = 0; j < width; j++)
        {
            int z = (originTileZ + j) * TileBlocks + TileBlocks / 2;
            for (int i = 0; i < width; i++)
            {
                int x = (originTileX + i) * TileBlocks + TileBlocks / 2;
                (float temperature, float rainfall) = climateAt(x, z);
                float precipitation = Precipitation(cloudness(rainfall, x, z));
                float snow = precipitation > 0f ? SnowShare(temperature) : 0f;
                texels[at++] = ToByte(precipitation);
                texels[at++] = ToByte(snow);
                if (precipitation > 0f) rainyTiles++;
                if (precipitation > heaviest) heaviest = precipitation;
            }
        }
    }

    /// <summary>The game's precipitation from rain cloudness: what rises above half way (the climate event's Rainfall).</summary>
    internal static float Precipitation(float rainCloudness) => Math.Clamp(rainCloudness - 0.5f, 0f, 1f);

    /// <summary>
    /// How much of it falls as snow: the game turns rain to snow below about 4 degrees, judged here
    /// <see cref="SnowJudgedAboveSea"/> blocks above sea level, blended over three degrees so a
    /// snow line is a soft change, not an edge.
    /// </summary>
    internal static float SnowShare(float rawTemperature)
    {
        float degrees = Climate.GetScaledAdjustedTemperatureFloatClient((int)rawTemperature, SnowJudgedAboveSea);
        return Math.Clamp((4.5f - degrees) / 3f, 0f, 1f);
    }

    static byte ToByte(float value) => (byte)Math.Clamp((int)MathF.Round(value * 255f), 0, 255);

    static int FloorDiv(int a, int b) => (int)Math.Floor((double)a / b);
}
