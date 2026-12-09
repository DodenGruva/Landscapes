
// Fog application and far sky-fade structure adapted from Farseer's region.fsh
// (github.com/ViciousBadger/VSMod-Farseer, MIT, (c) Badgerson). Unlike Farseer we
// have real per-vertex surface colors, shaded with screen-space-derivative normals.

in vec4 worldPos;
in vec4 vertexColor;
#ifdef VH_PACKED
// Per-quad surface flags from the packed vertex stage (0.5.4-dev.47):
// bit 0 = exposed solid top eligible for shader-driven seasonal snow.
flat in int vhSurfaceFlags;
uniform vec4 rgbaFogIn;
#define rgbaFog rgbaFogIn
#define yLevel terrainPos.y
#endif
#ifndef VH_PACKED
in float yLevel;
in vec4 rgbaFog;
#endif
in float dist;
#ifndef VH_NO_SEAM
in float radialDistance;
#endif
in float fogAmount;
in float edgeFade;
#ifndef VH_PACKED
in vec3 tint;
in float tintAlpha;
in float snowLineAtVertex;
in vec2 frostAtVertex;
#endif
in vec3 terrainPos;
#ifndef VH_NO_SEAM
in vec3 sectionLocal;
#endif

uniform float fogDensityIn;
uniform float fogMinIn;
uniform float horizonFog;
uniform vec3 sunPosition;
uniform vec3 sunColor;
uniform float dayLight;
uniform float cacheHandoffDistance;

// Which quarters of this section a coarse stand-in covers: one bit per child section,
// qz * 2 + qx. Zero is the whole section - every ordinary draw, and what a program that never
// sets it reads. Only the passes drawn section by section set it; opaque ground is limited by
// selecting its clusters instead. See LodStandInPolicy and lodownershiptest.fsh.
#ifdef VH_WATER_INDIRECT
flat in int vhStandInQuartersRecord;
#define vhStandInQuarters vhStandInQuartersRecord
#else
uniform int vhStandInQuarters;
#endif

// Per-cell vanilla ownership. One texel per 32x32x32 vanilla render chunk, stored as Y
// slices stacked down a single 2D texture because the public client API binds 2D textures
// only. maskEnabled stays 0 until the chunk mask is both requested and uploaded, so the
// default path is exactly the distance handoff above. Addressing must match
// VanillaReadinessMask.TexelIndex; a static check holds the two together.
uniform sampler2D readinessMask;
uniform int maskEnabled;
uniform int maskMinX;
uniform int maskMinZ;
uniform int maskWidth;
uniform int maskDepth;
uniform int maskCapacity;
uniform int maskVerticalChunks;

// 1 paints hidden pixels red instead of hiding them. Diagnostic only.
uniform int maskDebug;

// ---- Cached water ------------------------------------------------------------
//
// An optional near-field cutoff for cached WATER alone, measured in whole vanilla CHUNKS
// around the camera's own chunk, and OFF by default.
//
// No radius. A per-pixel distance test is a circle, a circle is a shape the world does not
// contain, and it reads as an effect painted over the terrain rather than as terrain - the
// same rule the blend band is built on. 0.3.141 used a radius and drew a hard ring across
// every lake; 0.3.144 shrank it and drew a smaller one. So this is a Chebyshev distance in
// 32-block chunk columns: its boundary can only ever run along chunk edges, in the game's own
// grid, and at the default of zero it does not exist at all.
//
// The boundary between cached water and vanilla's is the ownership mask below - vanilla's
// real chunk footprint - exactly as it is for solid ground. This is only a fallback for the
// near field, where the mask can be slow to commit and the engine's own water is transparent
// enough for a cached sheet under it to tint it. See .dlwater.
uniform int waterNearChunks;

// The camera's own vanilla chunk column, as two integer scalars. Never a Vec2i: the client's
// only integer-pair setter reaches glUniform2f, which an integer uniform rejects outright, so
// the value would silently stay at zero. See G42.
uniform int camChunkX;
uniform int camChunkZ;

// Cached water obeys the ownership mask exactly as solid ground does, at every distance.
// There is no outward allowance and no radius: an allowance measured from the camera is a
// circle, and a circle drew cached water straight into chunks vanilla was already drawing.
// The boundary is the mask's own 32-block cells, so it falls on vanilla chunk edges and
// nowhere else.

// 1 gives cached water the engine's own opacity instead of a flat constant. chunkliquid.vsh
// grades water by view angle - about 16% opaque looking straight down at a pond at your feet,
// clamped fully opaque by roughly 25 blocks out - so a flat 0.66 is simultaneously too opaque
// up close and too transparent at the seam, where it let the cached lakebed show through a
// surface vanilla draws solid. This is a property of the surface, not a correction, so it is
// applied everywhere rather than on the band: band-weighting it would create a fresh seam of
// its own.
uniform int waterFresnel;

// The two surface terms vanilla's water has and cached water did not, both weighted by the
// SAME blend band the ground uses - full at the vanilla seam, relaxing outward in the band's
// own 8-block steps.
//
// glint is the specular sun reflection on a noise-perturbed surface normal. It is the loudest
// single difference on a sunny day: the game's water is shiny to the horizon and ours went
// matte at the line. foam is vanilla's open-water surface noise, which is the same argument
// bandSpeckle makes for ground - vanilla's water is never one flat colour.
//
// Band-weighted rather than global because these are the expensive per-pixel terms, because
// past the band fog dominates and the detail is sub-pixel anyway, and because the whole point
// is to match vanilla where vanilla is standing next to us.
//
// What is NOT reproduced here is vanilla's shoreline rim, which it derives by sampling the
// depth texture during OIT. This shader runs in the opaque stage where that same depth buffer
// is the live render target, and sampling an attachment while it is bound is undefined. That
// held for the opaque program; the OIT program draws the shore through vhShoreDepth below.
uniform float waterGlint;
uniform float waterFoam;

// How strong shore foam is, 0 to 2, where one is vanilla's own strength. Zero reads no depth;
// below zero paints the term itself, for `.dlwater shore paint`.
//
// Vanilla's foam term is a SHALLOW-water effect and nothing else. It reads the depth buffer to
// find how far the bed is behind the surface and multiplies that by 1500, so deep water drives
// the term to exactly zero: `clamp(1 - diffTotal * 1500 - ...)`. Foam is what vanilla draws at
// a shoreline, not on open water.
//
// The term is held apart from waterFoam, which amplifies open-water grain to the accepted 1.6:
// that factor on the shore would stand 1.6x brighter than vanilla across the seam.
//
// Substituting a guess for the depth is what this must never go back to. For three builds that
// guess was "infinitely shallow", which pinned the effect at its maximum over every lake and
// ocean, about a third of the water's own brightness, and most of why cached water measured
// 1.7x vanilla's across the seam and read as flat bright paint.
uniform float waterShoreFoam;

// The highest PRE-TEXTURE Fresnel alpha cached water may reach, 0.05 to 2. Vanilla clamps
// this intermediate value to 2 before climate-mapped texture alpha, foam and atmospheric fog
// turn it into the final 0..1 material alpha.
//
// Vanilla's own fresnel saturates: past roughly 200 blocks its water is fully opaque, and ours
// agrees with it because it is the same formula. Vanilla gets away with that because it stops
// drawing water at 80% of the view distance and you never see the far end - this mod draws it
// all the way out, so this cap preserves some bed visibility before atmospheric fog takes over.
//
// The bed beneath is now shaded by the water standing over it, one light level per block, so
// the depth information the eye reads in vanilla's water is already sitting under ours. Holding
// a little material transparency back is what lets it through, and it costs no geometry:
// painting the same gradient onto the surface instead breaks a lake into one quad per depth step and
// measured +75% of the water buffer.
uniform float waterMaxAlpha;

// Match chunkopaque's ground treatment beneath the engine's liquid-depth image.
// Independent of mesh depth shading and surface effects; .dlwater murk is a live A/B.
uniform int waterGroundMurk;
uniform int waterSurfaceVisible;

// The standard water tile from the game's live terrain atlas. Cached water previously used
// only the tile's average colour and omitted its alpha entirely. The dedicated surface shader
// applies the same stable block-tiled detail and alpha modulation as vanilla. The tint-slot
// check prevents the shared translucent buffer from putting this texture on lava or ice.
uniform int waterTextureEnabled;
uniform int waterTextureSlot;
uniform int waterTextureTintSlot;

// Engine state the liquid shader uses, uploaded under mod-owned names so nothing here can
// collide with a uniform the engine manages on its own programs. All are public API:
// ShaderUniforms.SunPosition3D / SunSpecularIntensity / WaterWaveCounter / WindWaveCounter /
// WaterFlowCounter / WindSpeed / PlayerPosForFoam, and Calendar.ReflectColor.
uniform vec3 vhSunPosRel;
uniform vec3 vhReflectColor;
uniform float vhSunSpecular;
uniform float vhWaterWave;
uniform float vhWaterStill;
uniform float vhWindWave;
uniform float vhWaterFlow;
uniform float vhWindSpeed;

// The engine's own foam anchor: an absolute world position re-based to a reference point that
// only moves when the player leaves a 200-block radius. Using it rather than a raw world
// coordinate is what keeps the noise both stable under the player and precise at map edges -
// and it puts our noise in exactly the phase vanilla's water is in.
uniform vec3 vhFoamOrigin;
// -------------------------------------------------------------------------------

// ---- Blend band --------------------------------------------------------------
//
// Cached terrain immediately outside the vanilla seam is made to resemble vanilla, relaxing
// back to its own appearance over a band, so the eye has no single line to find.
//
// The difference is a TEXTURE difference, not a colour one, and two attempts to treat it as a
// colour failed in play before that stuck. Vanilla terrain is never a single flat colour:
// every block shows a texture tile. Cached terrain is one averaged colour per block. Matching
// the average cannot close a difference that is not in the average, which is why a per-channel
// gain and then a darken/saturate pair each looked right on the terrain they were tuned on and
// worse than nothing on the next one. bandSpeckle below is the term that addresses the actual
// defect; darken and saturate remain, defaulting to neutral, because the average may still be
// slightly off once the variation is there.
//
// The band spreads what remains over many small steps; it does not delete it.
//
// One texel per 8x8 block cell, holding distance from the nearest vanilla-owned ground in
// cells. 8 blocks is a quarter of a vanilla chunk: fine enough to read as a smaller
// continuation of the game's blocky idiom, and never finer than one world block, which is
// the rule an earlier smooth radial transition broke - a gradient below the world's own grid
// reads as a GPU effect painted over the terrain rather than as terrain. Nothing here is a
// function of distance from the camera. Addressing must match
// VanillaSeamDistanceField.TexelIndex.
uniform sampler2D seamField;
uniform int bandEnabled;
uniform int bandMinCellX;
uniform int bandMinCellZ;
uniform int bandWidthCells;
uniform int bandDepthCells;
uniform int bandCapacity;

// Band reach in blocks, the ramp's step size in blocks, and how much of the correction to
// apply at the seam. Step is quantised no finer than the stored cell.
uniform float bandWidthBlocks;
uniform float bandStepBlocks;
uniform float bandStrength;

// How far the measured seam sits inside the seam a player can actually see, in blocks.
// Ownership is deliberately denied for the outermost chunk and a half of live vanilla
// terrain - the engine range-culls whole meshes and can stop drawing a chunk it still
// reports - so the field's zero is that much short of where vanilla's ground really ends.
// Without this the full correction would land underneath live vanilla, where nothing can
// see it, and the visible seam would get only part of it.
uniform float bandInnerBlocks;

// Two operators applied at full weight, both functions of the pixel rather than assertions
// about it. Darken is the measured luminance ratio at the seam; saturate is how much further
// from grey vanilla sits once both sides are normalised by their own luminance. A per-channel
// red/green/blue gain was tried first and failed in play: three multipliers tuned on grass
// encode grassland's own colour, so carrying them to sand applied grassland's correction to a
// colour that was never grassland.
uniform float bandDarken;
uniform float bandSaturate;

// The one that matters. Vanilla terrain is never a single flat colour: every block shows a
// texture tile, and at seam distances that reads as fine per-block speckle. Cached terrain is
// one averaged colour per block with nothing on top of it, so the transition is speckled to
// perfectly flat, and no adjustment to the average can close a difference that is not in the
// average. This puts the variation back - not by sampling vanilla's textures, which cached
// meshes carry no identity to look up, but by reproducing their statistics: one random value
// per world block, faded out across the band so it hands over to flat cached terrain
// gradually instead of at a line.
//
// Per BLOCK, never finer. Vanilla's own texture detail is below a pixel at this range anyway,
// and anything varying below the world's grid reads as an effect painted over the terrain.
uniform float bandSpeckle;

// 1 paints the band's weight instead of correcting it, so its shape can be judged from above
// before any colour decision is made. Diagnostic only.
uniform int bandDebug;

// The game's own block atlas, sampled directly. Not a recreation of vanilla's textures and
// not another approximation of their average - the real texels, on cached ground, faded in
// across the seam band by the same weight above.
//
// The rectangle arrives flat from the vertex stage; it is constant across a quad, and a quad
// can span forty blocks, so texture coordinates are derived from world position here rather
// than stored. That is also why the wrap needs explicit gradients: fract() tears once per
// block, and a GPU left to infer the derivative from it picks the coarsest mip on every
// block boundary and draws a grid of grey lines.
uniform sampler2D blockAtlas;
// Width and height in pixels. Not one number: a fresh install's block atlas is 4096 x 2048.
uniform vec2 blockAtlasSize;
uniform sampler2D blockTable;

uniform int blockTextureEnabled;
// Live block-table slot for vanilla snow (game:snowlayer-1, fallback game:snowblock), gated
// to 0 whenever the table is not current or snow could not be resolved, and the slot's row-2
// normalization mean so textured and far-field snow share one brightness.
uniform int vhSnowTextureSlot;
uniform vec3 vhSnowAlbedo;

// Independently published seasonal snow accumulation & 4-quadrant freshness field (0.5.4-dev.47).
// R = SeaLevel accumulation [-1..vhSnowAccumMax], G = MapSizeY-1 accumulation [-1..vhSnowAccumMax],
// B = bits 0..3 per-32-block quadrant freshness mask + bit 4 (16) prediction-valid flag. Declared
// for every terrain/water variant so LodTerrainSamplerLayout assigns one fixed unit across all programs.
uniform sampler2D vhSnowField;
uniform int vhSnowFieldEnabled;
uniform int vhSnowMinCellX;
uniform int vhSnowMinCellZ;
uniform int vhSnowCapacity;
uniform float vhSnowSeaLevel;
uniform float vhSnowMapHeight;
uniform float vhSnowAccumMax;

// Lit sections' block light (LodBlockLightTiles), and whether there is any to read.
uniform sampler2D blockLightTiles;
uniform int blockLightEnabled;

// Far Clouds' shadow (FarCloudShadows): the game's own volumetric cloud map, one texel per cloud
// tile, r the opacity and b, a the cloud slab's bottom and top in tiles above the cloud level.
// The origin is texel 0's near corner, camera-relative. Enabled is 0 whenever the map is not a
// fresh image of the clouds on screen, and the map is never read then.
uniform int vhCloudShadowEnabled;
uniform sampler2D vhCloudMap;
uniform sampler2D vhCloudShadowBounds;
uniform int vhCloudShadowBoundsReady;
uniform sampler2D vhCloudShadowProjection;
// Sun's horizontal shift per tile of height, inverse projection span (0 when absent), and padding.
uniform vec4 vhCloudProjection;
uniform vec2 vhCloudOrigin;
uniform float vhCloudLevel;
uniform float vhCloudTileSize;
uniform int vhCloudWidth;
// How much light full cover takes while the sun is up, 0-1 (`.dlclouds shadowdepth`).
uniform float vhCloudShadowDepth;
// How much of it fades out across the seam band toward vanilla, 0-1 (`.dlclouds seamfade`).
uniform float vhCloudShadowSeamFade;
// How solid the cloud over the player's own tile is, 0-1 (RainClouds.PlayerCover).
uniform float vhCloudPlayerCover;
// How much local weather ambient modifiers already dim the view at the seam, 0-1 (dev.52).
uniform float vhLocalWeatherDim;
uniform float vhCloudSunFade;
uniform float vhCloudWeatherLoss;
#include lodcloudshadow.fsh

// Ground under far weather (dev.43): the falling weather's own cells (FarRainTable), one texel per
// 50-block cell, r the amount 0-1 and g the type code (64 hail, 128 snow, 255 rain, 0 dry). The
// origin is texel 0's near corner, camera-relative. Enabled is 0 whenever there is no fresh field
// with precipitation in it, and the cells are never read then. vhWetGround is how much rain
// darkens the ground and how much snow and hail lighten it, 0-1 each (`.dlclouds wetground` etc.).
uniform int vhWetGroundEnabled;
uniform sampler2D vhWeatherCells;
uniform vec2 vhWeatherOrigin;
uniform float vhWeatherCellBlocks;
uniform vec3 vhWetGround;

// Distant lightning's ground glow (dev.85): flashes and bolts, x, z relative to the camera, the
// radius in blocks and the light, already scaled by Ground glow and the daylight fade. Count 0 is off.
uniform int vhGroundFlashCount;
uniform vec4 vhGroundFlashes[16];
uniform vec3 vhGroundFlashColour;
// Where each spot's light comes from (dev.91): x the source's world height (a flash's cloud base, a
// bolt's mid channel), y 1 for a bolt, whose light hills and forests block (the terrain shadow height
// map, when vhFlashShadows is 1).
uniform vec2 vhGroundFlashSource[16];
uniform int vhFlashShadows;

// Terrain shadows (LodShadowHeightField): the mean top of the land and its canopy per 8-block
// cell, height / 4096, 0 unknown, in a repeating ring. Strength 0 is off, and the map is read only
// above it. Wrap is the camera's X and Z modulo the span; reach is how far from the camera the
// ring always holds the cells it is asked for.
uniform sampler2D vhShadowHeights;
uniform float vhTerrainShadowStrength;
// Terrain shadow strength at the vanilla seam (matches vanilla's shadow darkness and sun fade; dev.52).
uniform float vhSeamTerrainShadow;
// Low-sun shadows (0.5.4-dev.56). The shadow-casting sun: the live azimuth held at or above
// sin(1.5 deg); zero means use sunPosition. sunPosition itself stays the real sun for lighting.
uniform vec3 vhShadowSunPos = vec3(0.0);
// Far-terrain sun fade: the -2.25..+1.5 deg emergence ramp (>= 0) while low-sun shadows are on;
// below 0 keeps dev.54's smoothstep(0.003, 0.05, sun.y).
uniform float vhFarShadowFade = -1.0;
// Sky-dome top-vs-side facing contrast preserved inside cloud and terrain shadows (0-1, 0 off).
uniform float vhShadowContrast;
uniform vec2 vhShadowWrap;
uniform float vhShadowSpan;
uniform float vhShadowReach;
// Small terrain shadows (dev.18 fallback): the highest top per 2-block cell, level 0 only.
// Replaced in normal play by the cached 3D LOD shadow map below (dev.53).
uniform sampler2D vhFineShadowHeights;
uniform float vhSmallShadowShare;
uniform vec2 vhFineShadowWrap;
uniform float vhFineShadowSpan;
uniform float vhFineShadowReach;
// Cached 3D LOD shadow map (0.5.3-dev.53): 2048x2048 sun-view depth map of packed L0-L2 geometry.
uniform sampler2DShadow vhLodShadowMap;
uniform int vhLodShadowMapReady;
uniform mat4 vhLodShadowMatrix;
uniform vec3 vhLodShadowOffset;
uniform vec2 vhLodShadowFade;
// Pre-baked 1-tap Horizon Mountain Shadow Map (0.5.3-dev.59): since 0.5.4-dev.57 a 1024x1024x2 RGBA16
// array (layer 0 far set, layer 1 full set); since 0.5.4-dev.58 holding three height-indexed blocker angles
// plus baked h0/4096 in disc mode, or dev.56's single ceiling in .x in point mode.
// vhSunDiscParams = (live apparent sun angle, sun half-height) in radians; radius 0 is dev.56's point sun.
// The engine's uniform scanner reads "sampler2DArray" as a sampler2D named "Array", so the comment hides this
// declaration from it and the renderer sets the unit by location (as for vhNoiseLut3d).
uniform /*by location*/ sampler2DArray vhHorizonShadowMap;
uniform int vhHorizonShadowReady;
uniform vec2 vhSunDiscParams;

// Sun-disc penumbra helpers: a verbatim copy of VanillaShadowShaderPatcher.SunDiscGlslHelpers (checked).
float vhDiscAreaAbove(float u)
{
    return clamp(0.5 - 0.5 * u, 0.0, 1.0);
}
float vhDiscShadowFromAngle(float vhTheta)
{
    float vhAFlat = vhDiscAreaAbove(-vhSunDiscParams.x / vhSunDiscParams.y);
    if (vhAFlat <= 1e-4) return vhTheta > 1e-5 ? 1.0 : 0.0;
    float vhARidge = vhDiscAreaAbove((vhTheta - vhSunDiscParams.x) / vhSunDiscParams.y);
    return clamp((vhAFlat - vhARidge) / vhAFlat, 0.0, 1.0);
}
float vhDiscShadowFromRise(float rise)
{
    return vhDiscShadowFromAngle(atan(rise));
}
float vhDiscBlockerAngle(vec4 vhTex, float y)
{
    float vhY = y / 4096.0;
    float vhS = 0.0;
    if (vhTex.y > 0.0002) vhS = max(vhS, (vhTex.x - vhY) / vhTex.y);
    if (vhTex.w > 0.0002) vhS = max(vhS, (vhTex.z - vhY) / vhTex.w);
    return atan(vhS);
}
float vhSampleHorizonShadow(vec4 vhTex, float y, float bias, float ramp)
{
    if (vhSunDiscParams.y <= 0.0) return clamp((vhTex.x * 4096.0 - (y + bias)) / ramp, 0.0, 1.0);
    float vhYc = y + bias;
    return 0.5 * (vhDiscShadowFromAngle(vhDiscBlockerAngle(vhTex, vhYc + 0.25 * ramp))
        + vhDiscShadowFromAngle(vhDiscBlockerAngle(vhTex, vhYc + 0.75 * ramp)));
}
float vhCoarseDiscShadow(float land, float rayBase, float along)
{
    return 0.5 * (vhDiscShadowFromRise((land - (rayBase + 1.5)) / along)
        + vhDiscShadowFromRise((land - (rayBase + 4.5)) / along));
}
uniform float blockTextureStrength;
uniform float blockTextureMipLimit;

// How many mip levels SHARPER than the distance warrants to sample.
//
// Correct minification is why a faithful texture does nothing here: shrink a 32-pixel tile
// into three screen pixels and the hardware hands back that tile's average, which - since the
// texture is applied as variation around the block's colour - multiplies by one and changes
// nothing at all. The detail is thrown away before it can be seen, and this reaches back up
// the mip chain for it. Zero is physically correct and invisible; higher is deliberately
// wrong, trading aliasing for detail the eye can actually resolve.
uniform float blockTextureDetail;

// The same for ground and walls in the band, which since dev.62 is its own value: zero, the
// level vanilla itself picks. This samples the game's own atlas object, so its filter and its
// mip cap are vanilla's, and that cap is what keeps vanilla's distant ground grainy rather
// than flat. Plant and leaf sheets keep blockTextureDetail.
uniform float groundTextureDetail;

// The block table, read here rather than in the vertex stage. Its rows are needed only inside
// the blend band, and the band is a ring of the screen against millions of vertices, so the
// fetches belong on the side that actually asks. -1 in the slot means the quad carries a
// plain colour and there is nothing to read.
#ifdef VH_PURE_SOLID
#define vhBlockSlot (-1)
#define vhFaceAxis 1
#endif
#ifndef VH_PURE_SOLID
flat in int vhBlockSlot;
// The quad's plane where the vertex stage knows it (see lodvertexinputs.vsh), 0 where it does not.
flat in int vhFaceAxis;
// Where this fragment sits on a plant's sheet. Read only when vhFaceAxis is 4, or 5 and 6 for leaves.
in vec2 vhPlaneUv;
#endif
// ------------------------------------------------------------------------------

// 1 applies vanilla's own rule that an up-facing surface never darkens with the sun.
uniform int flatTopLight;

// The four terms below each close one measured gap between this shader and vanilla's
// chunkopaque pair, and each has its own switch so a single dusk-to-night sweep can
// attribute what it sees. See .dllight. All default to on.
//
// 1 shades by the engine's own light vector, which follows the sun by day and swings
// to the moon once moonlight beats sunlight; 0 keeps shading by the sun all night.
// lightPosition is declared by fogandlight.fsh and uploaded by the engine on every
// Use(), so it costs nothing to read here.
uniform int lightMoonDir;

// 1 uses vanilla's ramp and floor, max(0.45, 0.5 + 0.5 * dot); 0 keeps the mod's
// 0.55 + 0.45 * max(0, dot), which is 22% too bright on every away-facing slope.
uniform int lightVanillaRamp;

// 1 lights by the engine's blended ambient colour, which is what vanilla's terrain
// actually multiplies by; 0 keeps sunColor * dayLight. This is the dominant term:
// vanilla builds its ambient from ReflectColor, which is floored at a blue night
// colour once the sun is down, while sunColor stays on the orange end of the sunlight
// ramp. Measured offline, the two hues invert after sundown - vanilla goes blue-grey
// and this shader goes orange.
uniform int lightAmbientColor;
uniform vec3 rgbaAmbientIn;

// Distant terrain's own light (dev.19): the game's ambient blend and daylight-brightening
// intensity without the weather where the player stands (LodSteadyFogColour). Ground takes the
// game's own values at the vanilla edge (vhSteadyFrom, the view distance) and these from
// vhSteadySpan blocks beyond it, so a storm over the player no longer dims the horizon.
uniform vec3 vhSteadyAmbient;
uniform float vhSeamShadowIntensity;
uniform float vhSteadyShadowIntensity;
uniform float vhSteadyFrom;
uniform float vhSteadySpan;

// Distance haze (dev.20): from the vanilla edge (vhHazeFrom) outward the ground goes toward
// vhHazeColour, reaching about two thirds of vhHazeStrength vhHazeDistance blocks further, thinner
// where the air between is high above sea level. Strength 0 is off.
uniform float vhHazeStrength;
uniform float vhHazeDistance;
uniform float vhHazeFrom;
uniform vec3 vhHazeColour;

// 1 applies vanilla's daylight brightening, 1 + max(0, shadowIntensity * 2 - 1.66)/1.5.
// shadowIntensity is the engine's DropShadowIntensity, which is 1 while the sun is high
// and falls to 0 as it sets, so this is worth 22.7% extra brightness at midday and
// nothing at dusk. Also declared and uploaded by fogandlight.fsh.
uniform int lightDayBoost;

// Vanilla's baked SUN LIGHT LEVEL, and the largest single error this shader has carried.
//
// applyLight multiplies by `lightColor.a`, the sun light level baked into every terrain
// vertex. The derivation that produced the ambient term below read the LOD case as "full
// sky light" and cancelled that factor as if it were 1. It is not: `bMax` renormalisation
// cancels the ambient colour's own mean, not the sun level, so the level survives and
// multiplies the pixel. Open sky is not level 31 either - it is the world's `sunBrightness`,
// 22 in the base game, which is 0.806 on the server's ramp. The world metadata packet hands
// the client that ramp cut to sixty-fourths (0.797), and the vertex byte the shader actually
// reads makes it 203/255.
//
// So every cached surface was 1/0.796 = 1.26x too bright, at every hour, on every block.
// Measured on a flat two-block test patch at the seam: cached granite gravel came out 1.39x
// vanilla's, of which 1.07x was the stored colour and the remaining 1.29x was this.
//
// Uploaded as 1.0 when `.dllight sun` is off, which is exactly the old behaviour and costs
// no branch. Only the vanilla-ambient path takes it: the sunColor fallback beside it is the
// pre-0.3.51 model kept for comparison, and scaling that would make it a third thing that
// was never either.
uniform float sunLightLevel;

// applyLight's terms for sky-lit ground with no block light (LodTerrainRenderer.VanillaSkyLight):
// the block brightness (the level-0 grey raised to minbrightness, "Light up all caves", when
// dynamic lights are on), the level-0 grey itself, and the contrast (1.05 with dynamic lights,
// 1.0 without). From the CPU, because the game's MINBRIGHT and DYNLIGHTS defines reach vertex
// shaders only.
uniform float vhBlockBrightness;
uniform float vhLevel0Grey;
uniform float vhLightContrast;

// 1 mixes the far dissolve band toward the sky the engine actually draws. Every engine
// shader that calls getSkyColorAt passes SkyDaylight, not DayLightStrength; the two
// differ by a factor of 1.25 and by a night floor, so the band this shader fades terrain
// into did not match the sky behind it, and the mismatch moved with the time of day.
// SkyDaylight is internal to the engine, but every input to it is public, so the renderer
// reconstructs it. See .dllight sky.
uniform int lightSkyDayLight;
uniform float skyDayLight;

// P4 horizon handoff. Zero preserves the established sky fade byte-for-byte; one changes only
// its target to the exact colour function used by the silhouette pass.
uniform int silhouetteEnabled;
uniform float silhouetteSkyTint;
uniform vec4 silhouetteColorTint;
uniform float silhouetteLightLevelBias;
uniform int silhouetteSeaLevel;

// ---- Per-section facts ------------------------------------------------------
//
// The two values below describe the section rather than the fragment. The established
// path sets each as a uniform before that section's draw; the indirect variant has no
// per-draw uniforms and receives them from the vertex stage as flat varyings, filled
// from LodGpuSectionRecord. The #defines keep the body below identical in both
// variants. See the matching block in lodterrainbody.vsh.
#ifdef VH_INDIRECT
flat in float vhColumnBlocks;
#ifndef VH_NO_SEAM
flat in ivec2 vhMaskSectionOrigin;
#define maskSectionOriginX vhMaskSectionOrigin.x
#define maskSectionOriginZ vhMaskSectionOrigin.y
#endif

#define columnBlocks vhColumnBlocks
#else
// This section's origin in whole vanilla chunks. Section origins are multiples of the
// chunk size, so this is exact, and adding a small local offset to it cannot round.
//
// Two scalars rather than one ivec2 on purpose. The client's only vector setter for a
// pair of integers is Uniform(name, Vec2i), which calls glUniform2f; against an integer
// uniform that is GL_INVALID_OPERATION and the value never arrives at all. See G42.
uniform int maskSectionOriginX;
uniform int maskSectionOriginZ;

// Blocks per column in the section being drawn (1 at level 0, doubling per level).
// Coarse sections merge whole neighbourhoods into one colour, and greedy meshing
// then fuses them into large single-colour quads; a little world-space variation
// scaled to the column size breaks those plates up without inventing detail.
// Scaling by column size is what keeps the pattern roughly constant on screen
// instead of aliasing into shimmer at distance.
uniform float columnBlocks;
#endif
// -----------------------------------------------------------------------------

// Live tint table. The alpha byte carries a tint SLOT plus a blend band:
//   0..63    opaque,     slot = alpha
//   64..127  water,      slot = alpha - 64
//   128..191 thin plant, slot = alpha - 128
// Slot 0 is the identity tint. One slot per distinct (climate map, season map) pair,
// because leaves pick a seasonal map per species and water has its own -- a single
// shared foliage tint left every tree the same colour and water untinted grey.
// Sampled at two heights and blended by vertex height: the climate maps are indexed
// by temperature, which drops with altitude, so one sample at the player's feet gave
// mountaintops the same lush green as the valley floor.
// Must equal LodTintRegistry.MaxSlots; LoadShader logs an error if it does not.
const int TINT_SLOTS = 64;

// Blend factors per band, now that alpha carries the slot instead of an opacity.
// Flowers are crossed quads in vanilla; as a solid cube they read as a grey blob, so
// they are drawn mostly see-through and the ground shows through them.
const float WATER_ALPHA = 0.66;
const float THIN_ALPHA = 0.50;

#ifdef VH_WATER_OIT
// Resolve the same shaded result through the engine's six-attachment contract.
// The macro follows the include so OIT() still writes the real glow attachment.
#include oit.fsh
vec4 outColor;
vec4 vhWaterGlow;
#define outGlow vhWaterGlow
#if SSAOLEVEL > 0
vec4 outGNormal;
vec4 outGPosition;
#endif
#else
layout(location = 0) out vec4 outColor;
layout(location = 1) out vec4 outGlow;
#if SSAOLEVEL > 0
layout(location = 2) out vec4 outGNormal;
layout(location = 3) out vec4 outGPosition;
#endif
#endif

#include noise3d.ash
uniform sampler3D vhNoiseLut3d;
uniform int vhNoiseLutEnabled;

// Hardware-trilinear 64x64x64 3D cubic-Hermite value noise (0.5.3-dev.107).
// Wraps integer cell modulo 64 before adding the Hermite fraction so float32 stays exact
// at large world coordinates (512k+ blocks). Falls back to engine valuenoise when off.
float vhValueNoise(vec3 p)
{
    if (vhNoiseLutEnabled == 1)
    {
        vec3 a = floor(p);
        vec3 d = p - a;
        d = d * d * (3.0 - 2.0 * d);
        vec3 cell = a - floor(a * (1.0 / 64.0)) * 64.0;
        return textureLod(vhNoiseLut3d, (cell + d + 0.5) * (1.0 / 64.0), 0.0).r;
    }
    return valuenoise(p);
}

// Same 64x64x64 3D value noise LUT sampled with hardware linear interpolation (no cubic
// Hermite bend). Used for the 1-block frost fine octave to match vanilla's per-vertex
// bilinear interpolation across each block face without extra texture fetches.
float vhValueNoiseLinear(vec3 p)
{
    if (vhNoiseLutEnabled == 1)
    {
        vec3 a = floor(p);
        vec3 d = p - a;
        vec3 cell = a - floor(a * (1.0 / 64.0)) * 64.0;
        return textureLod(vhNoiseLut3d, (cell + d + 0.5) * (1.0 / 64.0), 0.0).r;
    }
    return valuenoise(p);
}
#ifdef VH_PACKED
// Post-Early-Z climate, seasonal and frost tinting for packed terrain (0.5.3-dev.57).
// Runs only on the 1x winning visible pixels after the GL_EQUAL Z-prepass instead of on
// millions of hidden forest vertices.
uniform sampler2D slotTable;
uniform sampler2D climateField;
uniform sampler2D climateMaps;
uniform sampler2D seasonColumn;
uniform vec4 tintFallback[TINT_SLOTS];
uniform vec4 tintPages[TINT_SLOTS];
uniform float leafSeasonVariation;
uniform float leafSeasonFadeBlocks;
uniform int leafSeasonCheapRow;
uniform float climateFadeBlocks;
uniform int climateFieldEnabled;
uniform int climateTintEnabled;
uniform int climateMinCellX;
uniform int climateMinCellZ;
uniform int climateCapacity;
uniform float climateCellBlocks;
uniform float climateSeaLevel;
uniform int climateRainSeaLevel;
uniform float climateSnowMinY;
uniform float climateSnowStepY;
uniform float snowLineY;
uniform float seasonTemperature;
uniform float vhSeasonRel;
uniform int vhPlayerRefChunkX;
uniform int vhPlayerRefChunkZ;
uniform vec3 vhPlayerRefRem;
uniform int vhVanillaSeamSync;
uniform int vhClimateLinear;

vec4 climateCell(int cellX, int cellZ)
{
    int wrap = climateCapacity - 1;
    return texelFetch(climateField, ivec2(cellX & wrap, cellZ & wrap), 0);
}

// Same plane-snapping tolerance as lodownership.fsh (MASK_PLANE_SLACK = 1/32 block, G300).
// Defined here because VH_NO_SEAM shaders omit lodownership.fsh.
float vhSnapPlane(float v)
{
    float nearest = floor(v + 0.5);
    return abs(v - nearest) < 0.03125 ? nearest : v;
}

vec2 vhPerm2(vec2 x)
{
    vec2 y = ((x * 34.0) + 1.0) * x;
    return y - floor(y * (1.0 / 289.0)) * 289.0;
}

vec3 vhPerm3(vec3 x)
{
    vec3 y = ((x * 34.0) + 1.0) * x;
    return y - floor(y * (1.0 / 289.0)) * 289.0;
}

// Bit-exact integer-lattice shortcut for valuenoise(p) when p == floor(p):
// d == (0,0,0), so valuenoise reduces to o1.x = fract(perm(perm(perm(p.x)+p.y)+p.z)/41.0).
// Uses vec3 perms (9 scalar perms total instead of 48) while executing identical float32
// perm() arithmetic even past 700 blocks from playerReferencePos.
vec3 vhVanillaNoiseInt3(vec3 p0, vec3 p1, vec3 p2)
{
    vec3 k1 = vhPerm3(vec3(p0.x, p1.x, p2.x));
    vec3 k2 = vhPerm3(k1 + vec3(p0.y, p1.y, p2.y));
    vec3 k3 = vhPerm3(k2 + vec3(p0.z, p1.z, p2.z));
    return fract(k3 * (1.0 / 41.0));
}

// Single-point bit-exact valuenoise(p) without vanilla's 2 redundant scalar perms in perm(b.xyxy).
float vhValueNoiseFast(vec3 p)
{
    vec3 a = floor(p);
    vec3 d = p - a;
    d = d * d * (3.0 - 2.0 * d);
    vec2 k1 = vhPerm2(vec2(a.x, a.x + 1.0));
    vec4 k2 = perm(k1.xyxy + vec4(a.yy, a.y + 1.0, a.y + 1.0));
    vec4 c = k2 + a.zzzz;
    vec4 o1 = fract(perm(c) * (1.0 / 41.0));
    vec4 o2 = fract(perm(c + 1.0) * (1.0 / 41.0));
    vec4 o3 = o2 * d.z + o1 * (1.0 - d.z);
    vec2 o4 = o3.yw * d.x + o3.xz * (1.0 - d.x);
    return o4.y * d.y + o4.x * (1.0 - d.y);
}

// Bit-exact half-scale shortcut for valuenoise(c / 2.0) across the 3 integer corners of a 1x1
// block face: every corner lands on {0.0, 0.5, 1.0} inside one shared [a, a+1] lattice cube
// (where Hermite smoothstep equals t identically), cutting 48 scalar perms to 8 on even-Y
// horizontal ground and 14 on odd-Y ground or vertical walls.
vec3 vhVanillaNoiseHalfInt3(vec3 c0, vec3 c1, vec3 c2)
{
    vec3 p0 = c0 * 0.5;
    vec3 p1 = c1 * 0.5;
    vec3 p2 = c2 * 0.5;
    vec3 a = floor(min(p0, min(p1, p2)));
    vec3 t0 = p0 - a;
    vec3 t1 = p1 - a;
    vec3 t2 = p2 - a;
    vec2 k1 = vhPerm2(vec2(a.x, a.x + 1.0));
    if (t0.y == 0.0 && t1.y == 0.0 && t2.y == 0.0)
    {
        vec2 k2 = vhPerm2(k1 + a.y);
        vec2 o1 = fract(vhPerm2(k2 + a.z) * (1.0 / 41.0));
        vec2 o2 = fract(vhPerm2(k2 + a.z + 1.0) * (1.0 / 41.0));
        vec2 o30 = o2 * t0.z + o1 * (1.0 - t0.z);
        vec2 o31 = o2 * t1.z + o1 * (1.0 - t1.z);
        vec2 o32 = o2 * t2.z + o1 * (1.0 - t2.z);
        return vec3(
            o30.y * t0.x + o30.x * (1.0 - t0.x),
            o31.y * t1.x + o31.x * (1.0 - t1.x),
            o32.y * t2.x + o32.x * (1.0 - t2.x));
    }
    vec4 k2 = perm(k1.xyxy + vec4(a.yy, a.y + 1.0, a.y + 1.0));
    vec4 c = k2 + a.zzzz;
    vec4 o1 = fract(perm(c) * (1.0 / 41.0));
    vec4 o2 = fract(perm(c + 1.0) * (1.0 / 41.0));

    vec4 o30 = o2 * t0.z + o1 * (1.0 - t0.z);
    vec2 o40 = o30.yw * t0.x + o30.xz * (1.0 - t0.x);
    vec4 o31 = o2 * t1.z + o1 * (1.0 - t1.z);
    vec2 o41 = o31.yw * t1.x + o31.xz * (1.0 - t1.x);
    vec4 o32 = o2 * t2.z + o1 * (1.0 - t2.z);
    vec2 o42 = o32.yw * t2.x + o32.xz * (1.0 - t2.x);
    return vec3(
        o40.y * t0.y + o40.x * (1.0 - t0.y),
        o41.y * t1.y + o41.x * (1.0 - t1.y),
        o42.y * t2.y + o42.x * (1.0 - t2.y));
}

// Bit-exact shared-cell shortcut for valuenoise(c / S) across the 3 corners of a 1x1 block
// face (S = 24, 12, or 6): ~92% (/24), ~84% (/12), and ~69% (/6) of blocks lie inside one
// lattice cell, sharing all 8 corner hashes (14 scalar perms instead of 48).
vec3 vhVanillaNoiseSharedCell3(vec3 p0, vec3 p1, vec3 p2)
{
    vec3 a0 = floor(p0);
    vec3 a1 = floor(p1);
    vec3 a2 = floor(p2);
    if (all(equal(a0, a1)) && all(equal(a0, a2)))
    {
        vec2 k1 = vhPerm2(vec2(a0.x, a0.x + 1.0));
        vec4 k2 = perm(k1.xyxy + vec4(a0.yy, a0.y + 1.0, a0.y + 1.0));
        vec4 c = k2 + a0.zzzz;
        vec4 o1 = fract(perm(c) * (1.0 / 41.0));
        vec4 o2 = fract(perm(c + 1.0) * (1.0 / 41.0));

        vec3 d0 = p0 - a0; d0 = d0 * d0 * (3.0 - 2.0 * d0);
        vec4 o30 = o2 * d0.z + o1 * (1.0 - d0.z);
        vec2 o40 = o30.yw * d0.x + o30.xz * (1.0 - d0.x);

        vec3 d1 = p1 - a0; d1 = d1 * d1 * (3.0 - 2.0 * d1);
        vec4 o31 = o2 * d1.z + o1 * (1.0 - d1.z);
        vec2 o41 = o31.yw * d1.x + o31.xz * (1.0 - d1.x);

        vec3 d2 = p2 - a0; d2 = d2 * d2 * (3.0 - 2.0 * d2);
        vec4 o32 = o2 * d2.z + o1 * (1.0 - d2.z);
        vec2 o42 = o32.yw * d2.x + o32.xz * (1.0 - d2.x);

        return vec3(
            o40.y * d0.y + o40.x * (1.0 - d0.y),
            o41.y * d1.y + o41.x * (1.0 - d1.y),
            o42.y * d2.y + o42.x * (1.0 - d2.y));
    }
    return vec3(vhValueNoiseFast(p0), vhValueNoiseFast(p1), vhValueNoiseFast(p2));
}

// Sample the full 128x(16*pages) per-page mipmapped seasonal colour-map atlas using analytic
// triangle-plane gradients so minification matches vanilla's terrainTexLinear
// (GL_NEAREST_MIPMAP_LINEAR + GL_LINEAR, ClientPlatformWindows.GenSampler(true)) at grazing
// seam angles without ever bleeding across page boundaries.
vec3 seasonSampleGrad(int page, float uNorm, float vNorm, vec2 dUvDx, vec2 dUvDy)
{
    float u = clamp(uNorm, 0.01, 0.99);
    float v = clamp(vNorm, 0.5 / 16.0, 15.5 / 16.0);
    if (vhClimateLinear == 1)
    {
        ivec2 sz = textureSize(seasonColumn, 0);
        float pageCount = max(float(sz.y / 16), 1.0);
        vec2 gradScale = vec2(1.0, 1.0 / pageCount);
        return textureGrad(seasonColumn, vec2(u, (float(page) + v) / pageCount),
            dUvDx * gradScale, dUvDy * gradScale).rgb;
    }
    float tx = clamp(u * 128.0 - 0.5, 0.0, 127.0);
    float ty = clamp(v * 16.0 - 0.5, 0.0, 15.0);
    int x0 = int(floor(tx));
    int y0 = int(floor(ty));
    int x1 = min(x0 + 1, 127);
    int y1 = min(y0 + 1, 15);
    int baseRow = page * 16;
    vec3 c00 = texelFetch(seasonColumn, ivec2(x0, baseRow + y0), 0).rgb;
    vec3 c10 = texelFetch(seasonColumn, ivec2(x1, baseRow + y0), 0).rgb;
    vec3 c01 = texelFetch(seasonColumn, ivec2(x0, baseRow + y1), 0).rgb;
    vec3 c11 = texelFetch(seasonColumn, ivec2(x1, baseRow + y1), 0).rgb;
    return mix(mix(c00, c10, tx - float(x0)), mix(c01, c11, tx - float(x0)), ty - float(y0));
}

// Reconstruct the 3 corners (in vanilla's worldPos - playerReferencePos frame), barycentric
// weights, and continuous face-UV screen-space derivatives of the 1x1 block face triangle
// matching TopsoilTesselator / CubeFaceVertices + MeshData.AddQuadIndices (fixed (v0, v2)
// diagonal per face, no AO diagonal flipping).
void vhVanillaFaceTriangle(
    vec3 localPos, vec3 refDelta, int faceAxis, vec3 faceNormal, vec3 dslDx, vec3 dslDy,
    out vec3 c0, out vec3 c1, out vec3 c2, out vec3 w,
    out vec2 dUvDx, out vec2 dUvDy, out bool triFlip, out bool cornersInt)
{
    bool isX = faceAxis == 2;
    bool isZ = faceAxis == 3;
    // Snap the face's constant plane coordinate before flooring so NVIDIA sub-ULP interpolation
    // below an integer plane (G300/G414) never assigns a flat face to the neighbour block while
    // preserving half-block slabs and sub-block insets.
    float px = isX ? vhSnapPlane(localPos.x) : localPos.x;
    float py = (!isX && !isZ) ? vhSnapPlane(localPos.y) : localPos.y;
    float pz = isZ ? vhSnapPlane(localPos.z) : localPos.z;

    vec3 base;
    vec3 tU;
    vec3 tV;
    float u;
    float v;
    if (!isX && !isZ)
    {
        float bx = floor(px);
        float bz = floor(pz);
        float fx = clamp(px - bx, 0.0, 1.0);
        float fz = clamp(pz - bz, 0.0, 1.0);
        if (faceNormal.y >= 0.0)
        {
            // UP (+Y): v0=(0,1,0), v1=(0,1,1), v2=(1,1,1), v3=(1,1,0)
            base = vec3(bx, py, bz);
            tU = vec3(1.0, 0.0, 0.0);
            tV = vec3(0.0, 0.0, 1.0);
            u = fx;
            v = fz;
            dUvDx = vec2(dslDx.x, dslDx.z);
            dUvDy = vec2(dslDy.x, dslDy.z);
        }
        else
        {
            // DOWN (-Y): v0=(0,0,1), v1=(0,0,0), v2=(1,0,0), v3=(1,0,1)
            base = vec3(bx, py, bz + 1.0);
            tU = vec3(1.0, 0.0, 0.0);
            tV = vec3(0.0, 0.0, -1.0);
            u = fx;
            v = 1.0 - fz;
            dUvDx = vec2(dslDx.x, -dslDx.z);
            dUvDy = vec2(dslDy.x, -dslDy.z);
        }
    }
    else if (isX)
    {
        float by = floor(py);
        float bz = floor(pz);
        float fy = clamp(py - by, 0.0, 1.0);
        float fz = clamp(pz - bz, 0.0, 1.0);
        if (faceNormal.x >= 0.0)
        {
            // EAST (+X): v0=(1,0,0), v1=(1,1,0), v2=(1,1,1), v3=(1,0,1)
            base = vec3(px, by, bz);
            tU = vec3(0.0, 0.0, 1.0);
            tV = vec3(0.0, 1.0, 0.0);
            u = fz;
            v = fy;
            dUvDx = vec2(dslDx.z, dslDx.y);
            dUvDy = vec2(dslDy.z, dslDy.y);
        }
        else
        {
            // WEST (-X): v0=(0,0,1), v1=(0,1,1), v2=(0,1,0), v3=(0,0,0)
            base = vec3(px, by, bz + 1.0);
            tU = vec3(0.0, 0.0, -1.0);
            tV = vec3(0.0, 1.0, 0.0);
            u = 1.0 - fz;
            v = fy;
            dUvDx = vec2(-dslDx.z, dslDx.y);
            dUvDy = vec2(-dslDy.z, dslDy.y);
        }
    }
    else
    {
        float bx = floor(px);
        float by = floor(py);
        float fx = clamp(px - bx, 0.0, 1.0);
        float fy = clamp(py - by, 0.0, 1.0);
        if (faceNormal.z < 0.0)
        {
            // NORTH (-Z): v0=(0,0,0), v1=(0,1,0), v2=(1,1,0), v3=(1,0,0)
            base = vec3(bx, by, pz);
            tU = vec3(1.0, 0.0, 0.0);
            tV = vec3(0.0, 1.0, 0.0);
            u = fx;
            v = fy;
            dUvDx = vec2(dslDx.x, dslDx.y);
            dUvDy = vec2(dslDy.x, dslDy.y);
        }
        else
        {
            // SOUTH (+Z): v0=(1,0,1), v1=(1,1,1), v2=(0,1,1), v3=(0,0,1)
            base = vec3(bx + 1.0, by, pz);
            tU = vec3(-1.0, 0.0, 0.0);
            tV = vec3(0.0, 1.0, 0.0);
            u = 1.0 - fx;
            v = fy;
            dUvDx = vec2(-dslDx.x, dslDx.y);
            dUvDy = vec2(-dslDy.x, dslDy.y);
        }
    }

    c0 = refDelta + base;
    c2 = refDelta + base + tU + tV;
    triFlip = v >= u;
    if (triFlip)
    {
        c1 = refDelta + base + tV;
        w = vec3(1.0 - v, v - u, u);
    }
    else
    {
        c1 = refDelta + base + tU;
        w = vec3(1.0 - u, u - v, v);
    }
    // tU and tV are unit integer vectors, so all 3 corners are exact integers iff c0 is.
    cornersInt = all(equal(c0, floor(c0)));
}

vec3 seasonAt(int page, vec3 p, bool leaves)
{
    float rowNoise;
    if (leafSeasonCheapRow != 0)
    {
        vec3 cell = floor(p * 0.25);
        rowNoise = fract(dot(cell, vec3(0.1031, 0.0973, 0.1249)) * 13.0);
    }
    else
    {
        rowNoise = leaves
            ? (vhValueNoise(p / 6.0) + vhValueNoise(p / 2.0) - 0.55) * 1.25
            : (vhValueNoise(p / 24.0) + vhValueNoise(p / 12.0) - 0.55) * 1.25;
    }
    int row = clamp(int(rowNoise * 16.0), 0, 15);
    int col = clamp(int(clamp(vhSeasonRel + 1.0 / 40.0, 0.01, 0.99) * 128.0), 0, 127);
    return texelFetch(seasonColumn, ivec2(col, page * 16 + row), 0).rgb;
}

vec4 climateColor(int page, float temperature, float rainfall)
{
    if (vhClimateLinear == 1)
    {
        ivec2 mapSize = textureSize(climateMaps, 0);
        float u = (clamp(temperature, 0.0, 255.0) + 0.5) / float(mapSize.x);
        float v = (float(page * 256) + clamp(rainfall, 0.0, 255.0) + 0.5) / float(mapSize.y);
        return textureLod(climateMaps, vec2(u, v), 0.0);
    }
    float u = clamp(temperature, 0.0, 255.0);
    float v = clamp(rainfall, 0.0, 255.0);
    int x0 = clamp(int(u), 0, 254);
    int y0 = clamp(int(v), 0, 254);
    int row = page * 256;
    vec4 c00 = texelFetch(climateMaps, ivec2(x0, row + y0), 0);
    vec4 c10 = texelFetch(climateMaps, ivec2(x0 + 1, row + y0), 0);
    vec4 c01 = texelFetch(climateMaps, ivec2(x0, row + y0 + 1), 0);
    vec4 c11 = texelFetch(climateMaps, ivec2(x0 + 1, row + y0 + 1), 0);
    float fx = u - float(x0);
    float fy = v - float(y0);
    return mix(mix(c00, c10, fx), mix(c01, c11, fx), fy);
}
#endif
#include dither.fsh
#include fogandlight.fsh
#include skycolor.fsh
#include underwatereffects.fsh
#include lodsilhouettecolor.fsh

// Declares vanillaWaterDepth, the vanilla-only snapshot the junction test below reads too.
#include lodwatermurk.fsh
uniform int waterJunctionDepth;
// Takes a pixel of the target being drawn to its texel in that snapshot: 1 when drawing the
// quarter image itself, about 0.25 when the majority pass draws at full resolution.
uniform vec2 vhWaterDepthTexelScale = vec2(1.0);

// Full-resolution OIT revealage copied after vanilla liquid and before cached water. The
// copy is immutable while this shader draws, so it is safe to sample even though the live
// revealage texture remains attached to the transparent framebuffer. It closes only actual
// surface-coverage holes in an owned boundary cell; ordinary vanilla pixels still win.
uniform sampler2D vanillaOitRevealage;
uniform int waterJunctionSurface;
// The same revealage copied after the game's clouds and before its chunks (OIT 0.365), when
// Ready is 1. Clouds, rain, snow and hail lower revealage too; revealage multiplies, so the copy
// above divided by this one is what the game's chunks alone added.
uniform sampler2D vanillaOitRevealageBefore;
uniform int vanillaOitRevealageBeforeReady;

#ifdef VH_WATER_OIT
// The opaque scene's depth, so the bed behind cached water. It stays attached to the
// transparent framebuffer, read here with depth writes off as chunkliquid.fsh reads depthTex.
// The near and far planes go under our own names: fogandlight.fsh's zNear and zFar keep their
// defaults in these programs, and the accepted underwater murk is built on those.
uniform sampler2D vhShoreDepth;
uniform float vhZNear;
uniform float vhZFar;

// fogandlight.fsh's linearDepth: distance along the view as a share of the far plane. Vanilla's
// 1500 is in those units, so shore foam reaches further the further the far plane stands. This
// keeps that same scale, because vanilla's water beside us is drawn on it.
float vhLinearDepth(float depthSample)
{
    depthSample = 2.0 * depthSample - 1.0;
    return 2.0 * vhZNear / (vhZFar + vhZNear - depthSample * (vhZFar - vhZNear));
}

// One sample of chunkliquid.fsh's depth difference. Scene depth nearer than the water by more
// than vanilla's 0.001 is something in front of it, such as grass, and does not count.
float vhShoreGap(float ownDepth, ivec2 pixel, ivec2 lastPixel)
{
    float scene = texelFetch(vhShoreDepth, clamp(pixel, ivec2(0), lastPixel), 0).r;
    float gap = ownDepth - vhLinearDepth(scene);
    return gap < 0.001 ? abs(gap) : 0.0;
}
#endif
