using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using VintageHorizons.Render;

namespace VintageHorizons;

public partial class LodTerrainRenderer
{
    /// <summary>
    /// Ground under far weather (dev.43): how much rain darkens distant ground, as wet ground, and how
    /// much snow and hail lighten it, 0-1 each (<see cref="CloudLook"/>). 0 leaves that kind unchanged.
    /// Reads the falling weather's own cells, so it needs Far Clouds.
    /// </summary>
    public float WetGroundDarkening { get; set; } = CloudLook.Default.WetGround;
    public float SnowGroundLightening { get; set; } = CloudLook.Default.SnowGround;
    public float HailGroundLightening { get; set; } = CloudLook.Default.HailGround;

    /// <summary>This frame's weather field for the ground, or null when the ground is left as it is.</summary>
    FarRainTable.Result? groundWeather;
    bool weatherGroundUploadErrorLogged;
    readonly Vec2f groundWeatherOrigin = new();
    readonly Vec3f groundWeatherStrength = new();

    /// <summary>
    /// Once a frame, before cached terrain draws. Uses the field the weather pass last published (the
    /// table updates after terrain, so this is last frame's field) and shares its uploaded texture.
    /// </summary>
    void PrepareWeatherGround()
    {
        groundWeather = null;
        if (WetGroundDarkening <= 0f && SnowGroundLightening <= 0f && HailGroundLightening <= 0f) return;
        // No cloud map, no field: the field is cleared whenever Far Clouds' map goes away.
        if (rainFieldMap == null || rainTable.Latest is not { PrecipitatingTiles: > 0 } field) return;
        if (!ReferenceEquals(field, uploadedRain))
        {
            try
            {
                UploadRainTable(field);
                uploadedRain = field;
            }
            catch (Exception e)
            {
                if (!weatherGroundUploadErrorLogged)
                {
                    weatherGroundUploadErrorLogged = true;
                    capi.Logger.Warning("[Landscapes] weather ground table upload failed: {0}", e.Message);
                }
                return;
            }
        }
        if (rainLinearTexture == 0) return;
        groundWeather = field;
        groundWeatherOrigin.X = (float)(field.Grid.OriginTileX * (double)FarRainTable.TileBlocks - camPos.X);
        groundWeatherOrigin.Y = (float)(field.Grid.OriginTileZ * (double)FarRainTable.TileBlocks - camPos.Z);
        groundWeatherStrength.Set(Math.Clamp(WetGroundDarkening, 0f, 1f), Math.Clamp(SnowGroundLightening, 0f, 1f),
            Math.Clamp(HailGroundLightening, 0f, 1f));
    }

    void ApplyWeatherGround(IShaderProgram prog)
    {
        ApplyGroundLightning(prog);
        prog.Uniform("vhWetGroundEnabled", groundWeather != null ? 1 : 0);
        if (groundWeather == null) return;
        prog.BindTexture2D("vhWeatherCells", rainLinearTexture, LodTerrainSamplerLayout.WeatherCells);
        prog.Uniform("vhWeatherOrigin", groundWeatherOrigin);
        prog.Uniform("vhWeatherCellBlocks", (float)FarRainTable.TileBlocks);
        prog.Uniform("vhWetGround", groundWeatherStrength);
    }

    void RebindWeatherGround(IShaderProgram target)
    {
        if (groundWeather != null)
            target.BindTexture2D("vhWeatherCells", rainLinearTexture, LodTerrainSamplerLayout.WeatherCells);
    }

    /// <summary>For <c>.dlclouds</c>: whether the ground under far weather is drawing, and why not.</summary>
    internal string WeatherGroundStatus()
    {
        if (WetGroundDarkening <= 0f && SnowGroundLightening <= 0f && HailGroundLightening <= 0f)
            return "ground under weather off";
        if (groundWeather != null) return "ground under weather drawing";
        if (rainFieldMap == null) return "ground under weather waiting for Far Clouds' weather";
        return rainTable.Latest == null ? "ground under weather waiting for the weather field"
            : "ground under weather idle: nothing falls in reach";
    }
}
