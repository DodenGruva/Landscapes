#include lodfragmentinputs.fsh
#include lodownership.fsh
void main()
{
    // Hoist derivatives before lodownershiptest.fsh discards vanilla-owned water pixels, so
    // surviving 2x2 quad partners at the chunk seam keep valid wave normals and atlas gradients.
    vec3 vhWorldDx = dFdx(worldPos.xyz);
    vec3 vhWorldDy = dFdy(worldPos.xyz);
    vec2 vhTerrainPosDx = dFdx(terrainPos.xz);
    vec2 vhTerrainPosDy = dFdy(terrainPos.xz);
#include lodownershiptest.fsh
#include lodbanddebug.fsh
#include lodsurfacecolor.fsh
#include lodsurfacefinish.fsh
#ifdef VH_WATER_OIT
    OIT(outColor, vhWaterGlow.r);
#endif
}
