using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;

namespace VintageHorizons;

/// <summary>
/// Keeps a vanilla chunk's centre and edge mesh pools on one shared bounding box across
/// edge-only re-tesselations and queued tesselation merges, and notifies the readiness tracker
/// when a chunk mesh is uploaded on the main thread.
///
/// <para>
/// When an adjacent chunk loads or changes, Vintage Story enqueues an edge-only re-tesselation
/// (<c>skipChunkCenter = true</c>). <c>ChunkTesselator.BeginProcessChunk</c> resets
/// <c>xMin..zMax</c> to 32/0, tessellates only the 1-block outer shell, leaves
/// <c>centerParts = null</c>, and writes a shell-only <c>boundingSphere</c>.
/// <c>ChunkRenderer.AddTesselatedChunk</c> then leaves <c>hostChunk.centerModelPoolLocations</c>
/// untouched on its earlier full-chunk sphere while replacing
/// <c>hostChunk.edgeModelPoolLocations</c> with the shell-only sphere. Because
/// <c>ModelDataPoolLocation.IsVisible</c> evaluates <c>FrustumCulling.InFrustumAndRange</c>
/// independently per pool location, sloped hillsides with trees/overhangs/neighbor-culled walls
/// can range-cull the 1-block outer shell while the 30x30x30 centre keeps drawing - opening a
/// 1-block-wide L-shaped tear along chunk edges.
/// </para>
/// <para>
/// Unifying the retained centre's pre-union source bounds with the incoming non-empty edge
/// bounds (and assigning that single conservative AABB to both pools) restores vanilla's own
/// one-sphere-per-chunk invariant without loosening frustum or shadow culling across unaffected
/// chunks.
/// </para>
/// </summary>
internal static class VanillaChunkBoundsPatch
{
    internal const string HarmonyId = "dodenslandscapes.chunkbounds";
    internal const int DimensionBoundary = 32768;

    // Plane.AABBisOutside computes `sphere.radius / 1.7320508f` in float32 before widening to
    // double, while Sphere stores `0.8660254f * extent`. Match that exact float32 division when
    // decoding and verifying conservative enclosure.
    const float PlaneSqrt3F = 1.7320508f;

    sealed class BoxedSphere
    {
        public Sphere Value;
        public BoxedSphere(Sphere value) => Value = value;
    }

    struct MergeState
    {
        public bool Captured;
        public bool HadCenter;
        public Sphere CenterSource;
        public Sphere SphereBefore;
        public bool IncomingHasCenter;
        public bool IncomingHasEdge;
        public int IncomingEdgeCount;
        public Sphere IncomingSphere;
    }

    static readonly object gate = new();
    static Harmony? harmony;
    static MethodInfo? addMethod;
    static MethodInfo? mergeMethod;
    static ILogger? logger;
    static volatile bool enabled = true;
    static volatile bool installed;
    static int prefixFailureLogged;
    static int mergeFailureLogged;

    static AccessTools.FieldRef<TesselatedChunk, TesselatedChunkPart[]?>? tessCenterParts;
    static AccessTools.FieldRef<TesselatedChunk, TesselatedChunkPart[]?>? tessEdgeParts;
    static AccessTools.FieldRef<TesselatedChunk, Sphere>? tessBoundingSphere;
    static AccessTools.FieldRef<TesselatedChunk, int>? tessPosX;
    static AccessTools.FieldRef<TesselatedChunk, int>? tessPosYAndDim;
    static AccessTools.FieldRef<TesselatedChunk, int>? tessPosZ;
    static AccessTools.FieldRef<ClientChunk, ModelDataPoolLocation[]?>? chunkCenterLocs;
    static AccessTools.FieldRef<ClientChunk, ModelDataPoolLocation[]?>? chunkEdgeLocs;

    // Pre-union full-chunk source bounds keyed weakly to the retained centre pool array or
    // queued TesselatedChunk, so repeated edge-only rebuilds never accumulate obsolete shells
    // and entries vanish automatically when a chunk re-tesselates or unloads.
    static readonly ConditionalWeakTable<ModelDataPoolLocation[], BoxedSphere> centerSourceBounds = new();
    static readonly ConditionalWeakTable<TesselatedChunk, BoxedSphere> queuedSourceBounds = new();

    static Action<VanillaChunkCell>? uploadListener;

    static long sphereUnions;
    static long mergeBoundsFixes;
    static long invalidBoundsSkipped;
    static long uploadNotifications;

    public static bool Installed => installed;
    public static bool Enabled
    {
        get => enabled;
        set => enabled = value;
    }

    public static string? NotInstalledReason { get; private set; }
    public static long SphereUnions => Volatile.Read(ref sphereUnions);
    public static long MergeBoundsFixes => Volatile.Read(ref mergeBoundsFixes);
    public static long InvalidBoundsSkipped => Volatile.Read(ref invalidBoundsSkipped);
    public static long UploadNotifications => Volatile.Read(ref uploadNotifications);

    public static void ResetTelemetry()
    {
        Interlocked.Exchange(ref sphereUnions, 0);
        Interlocked.Exchange(ref mergeBoundsFixes, 0);
        Interlocked.Exchange(ref invalidBoundsSkipped, 0);
        Interlocked.Exchange(ref uploadNotifications, 0);
    }

    public static void SetUploadListener(Action<VanillaChunkCell>? listener)
    {
        Volatile.Write(ref uploadListener, listener);
    }

    public static void ClearUploadListener(Action<VanillaChunkCell> listener)
    {
        Interlocked.CompareExchange(ref uploadListener, null, listener);
    }

    public static bool Install(ILogger log)
    {
        lock (gate)
        {
            logger = log;
            if (installed) return true;

            if (!TryBind(out MethodInfo? addTarget, out MethodInfo? mergeTarget, out string? reason))
            {
                NotInstalledReason = reason;
                log.Warning("[Landscapes] vanilla chunk-bounds patch not installed: {0}", reason);
                return false;
            }

            try
            {
                harmony ??= new Harmony(HarmonyId);
                harmony.Patch(
                    addTarget!,
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(VanillaChunkBoundsPatch), nameof(BeforeAddTesselatedChunk))),
                    postfix: new HarmonyMethod(AccessTools.Method(typeof(VanillaChunkBoundsPatch), nameof(AfterAddTesselatedChunk))));
                harmony.Patch(
                    mergeTarget!,
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(VanillaChunkBoundsPatch), nameof(BeforeMergeIfEqual))),
                    postfix: new HarmonyMethod(AccessTools.Method(typeof(VanillaChunkBoundsPatch), nameof(AfterMergeIfEqual))));
            }
            catch (Exception e)
            {
                try { harmony?.UnpatchAll(HarmonyId); }
                catch { }
                NotInstalledReason = $"Harmony patch failed: {e.Message}";
                log.Warning("[Landscapes] vanilla chunk-bounds patch not installed: {0}", NotInstalledReason);
                return false;
            }

            addMethod = addTarget;
            mergeMethod = mergeTarget;
            NotInstalledReason = null;
            prefixFailureLogged = 0;
            mergeFailureLogged = 0;
            installed = true;
            log.Debug("[Landscapes] vanilla chunk-bounds patch installed (unify centre/edge spheres on partial uploads).");
            return true;
        }
    }

    public static void Uninstall()
    {
        lock (gate)
        {
            Volatile.Write(ref uploadListener, null);
            if (!installed) return;
            bool failed = false;
            if (addMethod != null)
            {
                try
                {
                    harmony?.Unpatch(addMethod, HarmonyPatchType.All, HarmonyId);
                    addMethod = null;
                }
                catch (Exception e)
                {
                    failed = true;
                    logger?.Warning("[Landscapes] failed to unpatch AddTesselatedChunk: {0}", e.Message);
                }
            }
            if (mergeMethod != null)
            {
                try
                {
                    harmony?.Unpatch(mergeMethod, HarmonyPatchType.All, HarmonyId);
                    mergeMethod = null;
                }
                catch (Exception e)
                {
                    failed = true;
                    logger?.Warning("[Landscapes] failed to unpatch MergeIfEqual: {0}", e.Message);
                }
            }
            if (!failed) installed = false;
        }
    }

    internal static bool TryBind(out MethodInfo? addTarget, out MethodInfo? mergeTarget, out string? reason)
    {
        addTarget = null;
        mergeTarget = null;
        reason = null;

        try
        {
            addTarget = typeof(ChunkRenderer).GetMethod(
                "AddTesselatedChunk",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                new[] { typeof(TesselatedChunk), typeof(ClientChunk) },
                modifiers: null);
            if (addTarget == null)
            {
                reason = "ChunkRenderer.AddTesselatedChunk(TesselatedChunk, ClientChunk) not found";
                return false;
            }

            mergeTarget = typeof(TesselatedChunk).GetMethod(
                "MergeIfEqual",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                new[] { typeof(TesselatedChunk) },
                modifiers: null);
            if (mergeTarget == null || mergeTarget.ReturnType != typeof(bool))
            {
                reason = "TesselatedChunk.MergeIfEqual(TesselatedChunk) not found";
                return false;
            }

            tessCenterParts = AccessTools.FieldRefAccess<TesselatedChunk, TesselatedChunkPart[]?>("centerParts");
            tessEdgeParts = AccessTools.FieldRefAccess<TesselatedChunk, TesselatedChunkPart[]?>("edgeParts");
            tessBoundingSphere = AccessTools.FieldRefAccess<TesselatedChunk, Sphere>("boundingSphere");
            tessPosX = AccessTools.FieldRefAccess<TesselatedChunk, int>("positionX");
            tessPosYAndDim = AccessTools.FieldRefAccess<TesselatedChunk, int>("positionYAndDimension");
            tessPosZ = AccessTools.FieldRefAccess<TesselatedChunk, int>("positionZ");
            chunkCenterLocs = AccessTools.FieldRefAccess<ClientChunk, ModelDataPoolLocation[]?>("centerModelPoolLocations");
            chunkEdgeLocs = AccessTools.FieldRefAccess<ClientChunk, ModelDataPoolLocation[]?>("edgeModelPoolLocations");
            return true;
        }
        catch (Exception e)
        {
            reason = $"field/method binding failed: {e.Message}";
            return false;
        }
    }

    /// <summary>
    /// True when <paramref name="s"/> represents a non-empty, finite bounding box with
    /// non-negative extents on every axis. Empty uploads leave <c>boundingSphere</c> at default
    /// (all zero) or negative extents from <c>xMax - xMin = 0 - 32</c>; neither may ever be
    /// unioned into a live chunk's box.
    /// </summary>
    internal static bool HasValidBounds(in Sphere s)
    {
        if (!float.IsFinite(s.x) || !float.IsFinite(s.y) || !float.IsFinite(s.z)) return false;
        if (!float.IsFinite(s.radius) || !float.IsFinite(s.radiusY) || !float.IsFinite(s.radiusZ)) return false;
        if (s.radius < 0f || s.radiusY < 0f || s.radiusZ < 0f) return false;
        return s.radius > 0f || s.radiusY > 0f || s.radiusZ > 0f;
    }

    internal static bool SpheresMatchExactly(in Sphere a, in Sphere b) =>
        a.x == b.x && a.y == b.y && a.z == b.z
        && a.radius == b.radius && a.radiusY == b.radiusY && a.radiusZ == b.radiusZ;

    /// <summary>
    /// Computes the smallest conservative <see cref="Sphere"/> (AABB) whose stored float midpoint
    /// and <c>Plane.AABBisOutside</c> half-extents enclose both <paramref name="a"/> and
    /// <paramref name="b"/>.
    /// </summary>
    internal static Sphere UnionSpheres(in Sphere a, in Sphere b)
    {
        if (SpheresMatchExactly(a, b)) return a;

        double ahx = (double)(a.radius / PlaneSqrt3F);
        double ahy = (double)(a.radiusY / PlaneSqrt3F);
        double ahz = (double)(a.radiusZ / PlaneSqrt3F);
        double bhx = (double)(b.radius / PlaneSqrt3F);
        double bhy = (double)(b.radiusY / PlaneSqrt3F);
        double bhz = (double)(b.radiusZ / PlaneSqrt3F);

        double minX = Math.Min((double)a.x - ahx, (double)b.x - bhx);
        double maxX = Math.Max((double)a.x + ahx, (double)b.x + bhx);
        double minY = Math.Min((double)a.y - ahy, (double)b.y - bhy);
        double maxY = Math.Max((double)a.y + ahy, (double)b.y + bhy);
        double minZ = Math.Min((double)a.z - ahz, (double)b.z - bhz);
        double maxZ = Math.Max((double)a.z + ahz, (double)b.z + bhz);

        float mx = (float)((minX + maxX) * 0.5);
        float my = (float)((minY + maxY) * 0.5);
        float mz = (float)((minZ + maxZ) * 0.5);

        float dx = ConservativeWidth(mx, minX, maxX);
        float dy = ConservativeWidth(my, minY, maxY);
        float dz = ConservativeWidth(mz, minZ, maxZ);
        return new Sphere(mx, my, mz, dx, dy, dz);
    }

    static float ConservativeWidth(float mid, double minVal, double maxVal)
    {
        double reqHalf = Math.Max(maxVal - mid, mid - minVal);
        if (reqHalf <= 0.0) return 0f;
        float width = (float)(2.0 * reqHalf);
        // Ensure Plane.AABBisOutside's exact float32 `radius / 1.7320508f` covers [minVal, maxVal].
        for (int i = 0; i < 4; i++)
        {
            double actualHalf = (double)((Sphere.sqrt3half * width) / PlaneSqrt3F);
            if ((double)mid - actualHalf <= minVal && (double)mid + actualHalf >= maxVal)
                break;
            width = MathF.BitIncrement(width);
        }
        return width;
    }

    /// <summary>
    /// Pure bounds resolution for <c>TesselatedChunk.MergeIfEqual</c>, covering only the parts
    /// that survive the merge.
    /// </summary>
    internal static Sphere ResolveMergedBounds(
        bool thisHadCenter,
        in Sphere thisCenterSource,
        in Sphere thisSphereBefore,
        bool incomingHasCenter,
        bool incomingHasEdge,
        int incomingEdgeCount,
        in Sphere incomingSphere,
        out Sphere nextCenterSource,
        out bool hasNextCenterSource,
        out bool invalidSkipped)
    {
        invalidSkipped = false;

        if (incomingHasCenter)
        {
            // A newer full result supersedes prior queued parts completely.
            nextCenterSource = incomingSphere;
            hasNextCenterSource = HasValidBounds(incomingSphere);
            return incomingSphere;
        }

        if (!incomingHasEdge)
        {
            nextCenterSource = HasValidBounds(thisCenterSource) ? thisCenterSource : thisSphereBefore;
            hasNextCenterSource = thisHadCenter && HasValidBounds(nextCenterSource);
            return thisSphereBefore;
        }

        if (!thisHadCenter)
        {
            // Edge-only merged onto edge-only: keep the newest edge bounds with no stale growth.
            nextCenterSource = default;
            hasNextCenterSource = false;
            return incomingSphere;
        }

        // Edge-only merged onto a queued full upload: union retained center source with latest edge.
        Sphere centerBase = HasValidBounds(thisCenterSource) ? thisCenterSource : thisSphereBefore;
        nextCenterSource = centerBase;
        hasNextCenterSource = HasValidBounds(centerBase);

        if (incomingEdgeCount == 0)
        {
            // Empty edge replacement removes edge geometry; retain center's own bounds only.
            return centerBase;
        }

        if (!HasValidBounds(centerBase) || !HasValidBounds(incomingSphere))
        {
            invalidSkipped = true;
            return HasValidBounds(centerBase) ? centerBase : incomingSphere;
        }

        return UnionSpheres(centerBase, incomingSphere);
    }

    static bool TryReadFirstValidSphere(ModelDataPoolLocation[]? locations, out Sphere sphere)
    {
        sphere = default;
        if (locations == null) return false;
        for (int i = 0; i < locations.Length; i++)
        {
            ModelDataPoolLocation? loc = locations[i];
            if (loc == null || loc.IndicesEnd <= loc.IndicesStart) continue;
            if (HasValidBounds(loc.FrustumCullSphere))
            {
                sphere = loc.FrustumCullSphere;
                return true;
            }
        }
        return false;
    }

    static void BeforeAddTesselatedChunk(TesselatedChunk? tesschunk, ClientChunk? hostChunk)
    {
        if (!enabled || tesschunk == null || hostChunk == null) return;
        if (tessCenterParts == null || tessEdgeParts == null || tessBoundingSphere == null
            || chunkCenterLocs == null) return;

        try
        {
            TesselatedChunkPart[]? incomingCenter = tessCenterParts(tesschunk);
            TesselatedChunkPart[]? incomingEdge = tessEdgeParts(tesschunk);
            if (incomingCenter != null || incomingEdge == null) return;

            ModelDataPoolLocation[]? existingCenter = chunkCenterLocs(hostChunk);
            if (existingCenter == null || existingCenter.Length == 0) return;

            if (!centerSourceBounds.TryGetValue(existingCenter, out BoxedSphere? sourceBox))
            {
                if (!TryReadFirstValidSphere(existingCenter, out Sphere initialCenter))
                {
                    Interlocked.Increment(ref invalidBoundsSkipped);
                    return;
                }
                sourceBox = new BoxedSphere(initialCenter);
                centerSourceBounds.AddOrUpdate(existingCenter, sourceBox);
            }

            Sphere centerBase = sourceBox.Value;
            if (!HasValidBounds(centerBase))
            {
                Interlocked.Increment(ref invalidBoundsSkipped);
                return;
            }

            if (incomingEdge.Length == 0)
            {
                // Edge geometry became empty: restore center's pre-union source bounds so stale
                // edge extents do not linger on the retained centre pool locations.
                for (int i = 0; i < existingCenter.Length; i++)
                {
                    ModelDataPoolLocation? loc = existingCenter[i];
                    if (loc != null) loc.FrustumCullSphere = centerBase;
                }
                return;
            }

            ref Sphere incomingSphere = ref tessBoundingSphere(tesschunk);
            if (!HasValidBounds(incomingSphere))
            {
                Interlocked.Increment(ref invalidBoundsSkipped);
                return;
            }

            Sphere unified = UnionSpheres(centerBase, incomingSphere);
            incomingSphere = unified;
            for (int i = 0; i < existingCenter.Length; i++)
            {
                ModelDataPoolLocation? loc = existingCenter[i];
                if (loc != null) loc.FrustumCullSphere = unified;
            }
            Interlocked.Increment(ref sphereUnions);
        }
        catch (Exception e)
        {
            if (Interlocked.Exchange(ref prefixFailureLogged, 1) == 0)
                logger?.Warning("[Landscapes] chunk-bounds upload prefix failed: {0}", e.Message);
        }
    }

    static void AfterAddTesselatedChunk(TesselatedChunk? tesschunk, ClientChunk? hostChunk)
    {
        if (tesschunk == null || tessPosX == null || tessPosYAndDim == null || tessPosZ == null) return;

        // If a queued full+edge merge uploaded a new centre pool array, carry its pristine
        // pre-union centre bounds onto the new array so future edge-only rebuilds union against
        // the true centre rather than the earlier merged edge.
        if (enabled && hostChunk != null && chunkCenterLocs != null
            && queuedSourceBounds.TryGetValue(tesschunk, out BoxedSphere? queuedCenter))
        {
            queuedSourceBounds.Remove(tesschunk);
            ModelDataPoolLocation[]? uploadedCenter = chunkCenterLocs(hostChunk);
            if (uploadedCenter != null && uploadedCenter.Length > 0 && HasValidBounds(queuedCenter.Value))
            {
                centerSourceBounds.AddOrUpdate(uploadedCenter, new BoxedSphere(queuedCenter.Value));
            }
        }

        // Notify the active renderer on the main thread (ChunkTesselatorManager.OnBeforeFrame runs
        // at Before/0.99, immediately ahead of LodTerrainRenderer at Before/0.994). Always runs
        // even when sphere-union is toggled off so same-frame refresh and split detection still work.
        Action<VanillaChunkCell>? listener = Volatile.Read(ref uploadListener);
        if (listener == null) return;

        try
        {
            int posYAndDim = tessPosYAndDim(tesschunk);
            if (posYAndDim < 0) return;
            int dimension = posYAndDim / DimensionBoundary;
            if (dimension != 0) return;
            int localY = posYAndDim % DimensionBoundary;
            int posX = tessPosX(tesschunk);
            int posZ = tessPosZ(tesschunk);
            if (posX < 0 || posZ < 0) return;

            listener(new VanillaChunkCell(posX >> 5, localY >> 5, posZ >> 5));
            Interlocked.Increment(ref uploadNotifications);
        }
        catch
        {
        }
    }

    static void BeforeMergeIfEqual(TesselatedChunk? __instance, TesselatedChunk? otc, out MergeState __state)
    {
        __state = default;
        if (!enabled || __instance == null || otc == null) return;
        if (tessCenterParts == null || tessEdgeParts == null || tessBoundingSphere == null) return;

        try
        {
            TesselatedChunkPart[]? existingCenter = tessCenterParts(__instance);
            TesselatedChunkPart[]? incomingCenter = tessCenterParts(otc);
            TesselatedChunkPart[]? incomingEdge = tessEdgeParts(otc);
            Sphere existingSphere = tessBoundingSphere(__instance);
            Sphere centerSource = queuedSourceBounds.TryGetValue(__instance, out BoxedSphere? box)
                ? box.Value
                : existingSphere;

            __state = new MergeState
            {
                Captured = true,
                HadCenter = existingCenter != null,
                CenterSource = centerSource,
                SphereBefore = existingSphere,
                IncomingHasCenter = incomingCenter != null,
                IncomingHasEdge = incomingEdge != null,
                IncomingEdgeCount = incomingEdge?.Length ?? 0,
                IncomingSphere = tessBoundingSphere(otc),
            };
        }
        catch (Exception e)
        {
            if (Interlocked.Exchange(ref mergeFailureLogged, 1) == 0)
                logger?.Warning("[Landscapes] chunk-bounds merge prefix failed: {0}", e.Message);
        }
    }

    static void AfterMergeIfEqual(TesselatedChunk? __instance, bool __result, MergeState __state)
    {
        if (!__result || !__state.Captured || !enabled || __instance == null || tessBoundingSphere == null) return;

        try
        {
            Sphere resolved = ResolveMergedBounds(
                __state.HadCenter,
                __state.CenterSource,
                __state.SphereBefore,
                __state.IncomingHasCenter,
                __state.IncomingHasEdge,
                __state.IncomingEdgeCount,
                __state.IncomingSphere,
                out Sphere nextCenterSource,
                out bool hasNextCenterSource,
                out bool invalidSkipped);

            if (invalidSkipped)
            {
                Interlocked.Increment(ref invalidBoundsSkipped);
            }

            ref Sphere targetSphere = ref tessBoundingSphere(__instance);
            if (!SpheresMatchExactly(targetSphere, resolved))
            {
                targetSphere = resolved;
                Interlocked.Increment(ref mergeBoundsFixes);
            }

            if (hasNextCenterSource)
            {
                queuedSourceBounds.AddOrUpdate(__instance, new BoxedSphere(nextCenterSource));
            }
            else
            {
                queuedSourceBounds.Remove(__instance);
            }
        }
        catch (Exception e)
        {
            if (Interlocked.Exchange(ref mergeFailureLogged, 1) == 0)
                logger?.Warning("[Landscapes] chunk-bounds merge postfix failed: {0}", e.Message);
        }
    }
}
