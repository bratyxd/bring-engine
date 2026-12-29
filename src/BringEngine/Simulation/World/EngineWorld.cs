using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BringEngine.Assets;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Core.Threading;
using BringEngine.Rendering;
using BringEngine.Simulation.Animation;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.Particles;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Rig2D;
using BringEngine.Simulation.Tween;

namespace BringEngine.Simulation.World;

/// <summary>
/// Top-level unmanaged engine world aggregating all simulation & asset data tables.
/// Works 100% headlessly (zero SDL/GPU dependencies).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct EngineWorld
{
    public EntityTable Entities;
    public TransformTable Transforms;
    public CameraTable Cameras;
    public TweenTable Tweens;
    public AnimationTable Animations;
    public Rig2DTable Rigs;
    public ParticleTable Particles;
    public RenderComponentTables RenderComponents;
    public AssetRegistry Assets;
    public InputState Input;
    public ulong TickCount;
    public float TotalTime;

    public static EngineWorld Create(
        ref LinearArena persistentArena,
        int maxEntities = 16384,
        int maxParticles = 16384,
        int maxRig2DAssets = 128,
        int maxRig2DInstances = 256)
    {
        int maxAnimPlayers = maxEntities < 512 ? 128 : (maxEntities <= 1024 ? 256 : 1024);
        int maxSpritePlayers = maxEntities < 512 ? 512 : (maxEntities <= 1024 ? 1024 : 2048);
        int maxMeshRenderers = maxEntities <= 256 ? 1024 : (maxEntities <= 1024 ? 4096 : 8192);
        int maxSprites = maxEntities <= 256 ? 1024 : (maxEntities <= 1024 ? 2048 : 4096);
        int maxTexts = maxEntities <= 256 ? 256 : (maxEntities <= 1024 ? 512 : 1024);
        int maxLongTextBytes = maxEntities <= 256 ? 16384 : (maxEntities <= 1024 ? 32768 : 65536);

        return new EngineWorld
        {
            Entities = EntityTable.Create(ref persistentArena, maxEntities),
            Transforms = TransformTable.Create(ref persistentArena, maxEntities, maxEntities),
            Cameras = CameraTable.Create(ref persistentArena, 32),
            Tweens = TweenTable.Create(ref persistentArena, 4096),
            Animations = AnimationTable.Create(ref persistentArena, 256, 512, maxAnimPlayers, 256, maxSpritePlayers),
            Rigs = Rig2DTable.Create(ref persistentArena, maxRig2DAssets, maxRig2DInstances),
            Particles = ParticleTable.Create(ref persistentArena, maxParticles, 256),
            RenderComponents = RenderComponentTables.Create(ref persistentArena, maxMeshRenderers, maxSprites, maxTexts, maxLongTextBytes),
            Assets = AssetRegistry.Create(ref persistentArena, 1024, 512, 1024, 64, 256),
            Input = default,
            TickCount = 0,
            TotalTime = 0f,
        };
    }
}

public static unsafe class EngineWorldSystem
{
    public static void DestroyEntity(ref EngineWorld world, EntityId entity)
    {
        if (!EntitySystem.IsAlive(in world.Entities, entity))
        {
            return;
        }

        // Iterative zero-GC DFS over transform hierarchy so child/descendant entities (e.g. glTF sub-nodes) are destroyed too
        const int StackCap = 256;
        EntityId* stack = stackalloc EntityId[StackCap];
        int sp = 0;
        stack[sp++] = entity;

        while (sp > 0)
        {
            EntityId cur = stack[--sp];
            if (!EntitySystem.IsAlive(in world.Entities, cur))
            {
                continue;
            }

            // Collect direct children before TransformSystem.Remove clears their Parent links
            for (int i = world.Transforms.Count - 1; i >= 0; i--)
            {
                if (world.Transforms.Parent[i] == cur)
                {
                    EntityId child = world.Transforms.DenseEntity[i];
                    if (sp < StackCap)
                    {
                        stack[sp++] = child;
                    }
                    else
                    {
                        DestroyEntity(ref world, child);
                        if (i >= world.Transforms.Count)
                        {
                            i = world.Transforms.Count;
                        }
                    }
                }
            }

            TransformSystem.Remove(ref world.Transforms, cur);
            AnimationSystem.RemoveByEntity(ref world.Animations, cur);
            Rig2DSystem.RemoveByEntity(ref world.Rigs, cur);
            RenderComponentSystem.RemoveByEntity(ref world.RenderComponents, cur);
            TweenSystem.KillByEntity(ref world.Tweens, cur);
            EntitySystem.Destroy(ref world.Entities, cur);
        }
    }

    public static void DestroySceneObjects(ref EngineWorld world, SceneId scene, ref LinearArena tempArena)
    {
        TweenSystem.KillByScene(ref world.Tweens, scene);
        CameraSystem.DestroyByScene(ref world.Cameras, scene);
        ParticleSystem.DestroyByScene(ref world.Particles, scene);
        AnimationSystem.RemoveByScene(ref world.Animations, scene);
        Rig2DSystem.RemoveByScene(ref world.Rigs, scene);
        RenderComponentSystem.RemoveByScene(ref world.RenderComponents, scene);

        ArenaMarker mark = tempArena.SaveMarker();
        var entities = EntitySystem.CollectByScene(in world.Entities, scene, ref tempArena);
        for (int i = 0; i < entities.Length; i++)
        {
            EntityId e = entities[i];
            TransformSystem.Remove(ref world.Transforms, e);
            AnimationSystem.RemoveByEntity(ref world.Animations, e);
            Rig2DSystem.RemoveByEntity(ref world.Rigs, e);
            RenderComponentSystem.RemoveByEntity(ref world.RenderComponents, e);
            TweenSystem.KillByEntity(ref world.Tweens, e);
            EntitySystem.Destroy(ref world.Entities, e);
        }
        tempArena.Rollback(mark);
    }

    /// <summary>
    /// Advances core engine simulation systems (Tweens -> Transforms -> Animations -> Rig2D -> Particles -> Cameras -> Text clocks).
    /// Completely headless and zero-GC. Pass an optional JobScheduler* to accelerate large transform hierarchies
    /// and particle pools automatically above their parallel thresholds (small counts stay single-threaded inline).
    /// </summary>
    public static void StepCoreSystems(
        ref EngineWorld world,
        ref EngineAllocators alloc,
        float dt,
        float viewportWidth = 1280f,
        float viewportHeight = 720f,
        JobScheduler* jobs = null)
    {
        StepCoreSystems(ref world, ref alloc, dt, dt, viewportWidth, viewportHeight, jobs);
    }

    /// <summary>
    /// Advances core engine simulation systems with an independent <paramref name="particleDt"/> for
    /// <see cref="ParticleSystem.Step"/> so tooling/viewports can pause or time-scale particles without
    /// freezing or time-warping Tweens, Transforms, Animations, Rig2D, Cameras, or Text clocks.
    /// Completely headless and zero-GC.
    /// </summary>
    public static void StepCoreSystems(
        ref EngineWorld world,
        ref EngineAllocators alloc,
        float dt,
        float particleDt,
        float viewportWidth,
        float viewportHeight,
        JobScheduler* jobs = null)
    {
        TweenSystem.StepAll(ref world.Tweens, ref world.Transforms, ref world.Cameras, ref world.RenderComponents, ref world.Assets, dt);
        TransformSystem.PropagateHierarchy(ref world.Transforms, jobs);
        fixed (RenderComponentTables* rcPtr = &world.RenderComponents)
        {
            AnimationSystem.StepAll(ref world.Animations, dt, ref alloc.Frame, ref alloc.Scratch, rcPtr);
        }
        Rig2DSystem.StepAll(ref world.Rigs, in world.Transforms, dt, ref alloc.Frame, ref alloc.Scratch);
        ParticleSystem.Step(ref world.Particles, in world.Transforms, particleDt, jobs);
        CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, dt, viewportWidth, viewportHeight);
        RenderComponentSystem.StepTextAnimClocks(ref world.RenderComponents, dt);
        world.TickCount++;
        world.TotalTime += dt;
    }

    /// <summary>
    /// Default layer mask covering world-space layers 0..29 (matches CameraSystem.CreatePerspective).
    /// Excludes bit 30 (ProfilerOverlay) and bit 31 (UI HUD) so floating-origin shifts never disturb overlays.
    /// </summary>
    public const uint DefaultWorldLayerMask = 0x3FFF_FFFFu;

    private const byte RootFlagHasWorld = 1;
    private const byte RootFlagHasNonWorld = 2;
    private const byte RootFlagShifted = 4;

    /// <summary>
    /// Atomically shifts all world-space render/view subsystems inside EngineWorld by shiftOffset
    /// (Transforms, Cameras, Particle emitters &amp; live particles, Rig2D inertia &amp; world IK targets, and active Tweens),
    /// while strictly leaving non-world layers (UI HUD bit 31 and ProfilerOverlay bit 30 by default) untouched.
    /// Zero GC allocations; uses tempArena with guaranteed ArenaMarker rollback.
    /// </summary>
    /// <returns>Number of transforms shifted (shifted roots plus their descendants), or 0 if shiftOffset is zero or non-finite.</returns>
    public static int ShiftRenderOrigin(
        ref EngineWorld world,
        Vec3 shiftOffset,
        ref LinearArena tempArena,
        uint worldLayerMask = DefaultWorldLayerMask)
    {
        if (!float.IsFinite(shiftOffset.X) || !float.IsFinite(shiftOffset.Y) || !float.IsFinite(shiftOffset.Z))
        {
            return 0;
        }

        if (shiftOffset.X == 0f && shiftOffset.Y == 0f && shiftOffset.Z == 0f)
        {
            return 0;
        }

        int shiftedTransforms = 0;
        ArenaMarker mark = tempArena.SaveMarker();
        try
        {
            byte* rootFlags = null;
            int transformCount = (world.Transforms.Count > 0
                && world.Transforms.EntityToDense != null
                && world.Transforms.DenseEntity != null
                && world.Transforms.LocalPosition != null
                && world.Transforms.WorldPosition != null
                && world.Transforms.WorldMatrix != null
                && world.Transforms.Parent != null
                && world.Transforms.Depth != null)
                ? world.Transforms.Count
                : 0;

            if (transformCount > 0)
            {
                if (world.Transforms.NeedsDepthRecompute != 0)
                {
                    TransformSystem.RecomputeAllDepths(ref world.Transforms);
                }

                rootFlags = tempArena.Alloc<byte>(transformCount, 16);

                // 1. Classify transform hierarchy roots by attached render/view component LayerMasks
                if (world.RenderComponents.MeshRenderers != null)
                {
                    for (int i = 0; i < world.RenderComponents.MeshRendererCount; i++)
                    {
                        ref readonly MeshRendererData mr = ref world.RenderComponents.MeshRenderers[i];
                        ClassifyEntityRoot(in world.Transforms, rootFlags, mr.Entity, mr.LayerMask, worldLayerMask);
                    }
                }
                if (world.RenderComponents.Sprites != null)
                {
                    for (int i = 0; i < world.RenderComponents.SpriteCount; i++)
                    {
                        ref readonly SpriteData sp = ref world.RenderComponents.Sprites[i];
                        ClassifyEntityRoot(in world.Transforms, rootFlags, sp.Entity, sp.LayerMask, worldLayerMask);
                    }
                }
                if (world.RenderComponents.Texts != null)
                {
                    for (int i = 0; i < world.RenderComponents.TextCount; i++)
                    {
                        ref readonly TextData txt = ref world.RenderComponents.Texts[i];
                        ClassifyEntityRoot(in world.Transforms, rootFlags, txt.Entity, txt.LayerMask, worldLayerMask);
                    }
                }
                if (world.Rigs.Instances != null)
                {
                    for (int i = 0; i < world.Rigs.InstanceCount; i++)
                    {
                        ref readonly Rig2DInstanceData inst = ref world.Rigs.Instances[i];
                        ClassifyEntityRoot(in world.Transforms, rootFlags, inst.Entity, inst.LayerMask, worldLayerMask);
                    }
                }
                if (world.Cameras.Slots != null && world.Cameras.Alive != null)
                {
                    for (int i = 0; i < world.Cameras.Capacity; i++)
                    {
                        if (world.Cameras.Alive[i] == 0)
                        {
                            continue;
                        }

                        ref readonly CameraData cam = ref world.Cameras.Slots[i];
                        if (cam.Entity.IsValid)
                        {
                            ClassifyEntityRoot(in world.Transforms, rootFlags, cam.Entity, cam.LayerMask, worldLayerMask);
                        }

                        if (cam.Mode != CameraMode.Manual && cam.TargetEntity.IsValid)
                        {
                            ClassifyEntityRoot(in world.Transforms, rootFlags, cam.TargetEntity, cam.LayerMask, worldLayerMask);
                        }
                    }
                }
                if (world.Particles.Emitters != null && world.Particles.EmitterAlive != null)
                {
                    for (int i = 0; i < world.Particles.EmitterCapacity; i++)
                    {
                        if (world.Particles.EmitterAlive[i] == 0)
                        {
                            continue;
                        }

                        ref readonly ParticleEmitterData em = ref world.Particles.Emitters[i];
                        if (em.FollowEntity.IsValid)
                        {
                            ClassifyEntityRoot(in world.Transforms, rootFlags, em.FollowEntity, em.LayerMask, worldLayerMask);
                        }
                    }
                }

                // 2a. Shift world roots & pure gameplay container roots (skip pure non-world UI/ProfilerOverlay roots)
                for (int i = 0; i < transformCount; i++)
                {
                    if (world.Transforms.Depth[i] != 0)
                    {
                        continue;
                    }

                    byte flags = rootFlags[i];
                    if ((flags & RootFlagHasWorld) != 0 || (flags & RootFlagHasNonWorld) == 0)
                    {
                        world.Transforms.LocalPosition[i] += shiftOffset;
                        world.Transforms.WorldPosition[i] += shiftOffset;
                        ref Mat4 wm = ref world.Transforms.WorldMatrix[i];
                        wm.C3 = new Vec4(wm.C3.X + shiftOffset.X, wm.C3.Y + shiftOffset.Y, wm.C3.Z + shiftOffset.Z, wm.C3.W);
                        rootFlags[i] = (byte)(flags | RootFlagShifted);
                        shiftedTransforms++;
                    }
                }

                // 2b. Shift cached world translation on children of shifted roots (keep parent-relative LocalPosition intact!)
                for (int i = 0; i < transformCount; i++)
                {
                    if (world.Transforms.Depth[i] == 0)
                    {
                        continue;
                    }

                    int rootDense = ResolveRootDenseIndexByDense(in world.Transforms, i);
                    if (rootDense >= 0 && (rootFlags[rootDense] & RootFlagShifted) != 0)
                    {
                        world.Transforms.WorldPosition[i] += shiftOffset;
                        ref Mat4 wm = ref world.Transforms.WorldMatrix[i];
                        wm.C3 = new Vec4(wm.C3.X + shiftOffset.X, wm.C3.Y + shiftOffset.Y, wm.C3.Z + shiftOffset.Z, wm.C3.W);
                        shiftedTransforms++;
                    }
                }
            }

            // 3. Cameras (shift world cameras; leave UI HUD & ProfilerOverlay cameras untouched)
            if (world.Cameras.Slots != null && world.Cameras.Alive != null)
            {
                for (int i = 0; i < world.Cameras.Capacity; i++)
                {
                    if (world.Cameras.Alive[i] == 0)
                    {
                        continue;
                    }

                    ref CameraData cam = ref world.Cameras.Slots[i];
                    if ((cam.LayerMask & worldLayerMask) == 0u)
                    {
                        continue;
                    }

                    cam.Position += shiftOffset;
                    cam.LookTarget += shiftOffset;

                    // Keep cached matrices & frustum immediately valid if CameraSystem.UpdateAll has already run;
                    // otherwise sync ShakenPosition to the shifted Position without touching uninitialized matrices.
                    if (cam.Forward.LengthSq() > 0f)
                    {
                        cam.ShakenPosition += shiftOffset;
                        Vec3 r = new Vec3(cam.ViewMatrix.C0.X, cam.ViewMatrix.C1.X, cam.ViewMatrix.C2.X);
                        Vec3 u = new Vec3(cam.ViewMatrix.C0.Y, cam.ViewMatrix.C1.Y, cam.ViewMatrix.C2.Y);
                        Vec3 negF = new Vec3(cam.ViewMatrix.C0.Z, cam.ViewMatrix.C1.Z, cam.ViewMatrix.C2.Z);
                        cam.ViewMatrix.C3 = new Vec4(
                            -Vec3.Dot(r, cam.ShakenPosition),
                            -Vec3.Dot(u, cam.ShakenPosition),
                            -Vec3.Dot(negF, cam.ShakenPosition),
                            1f);
                        cam.ViewProjMatrix = Mat4.Multiply(in cam.ProjMatrix, in cam.ViewMatrix);
                        Mat4.TryInvert(in cam.ViewProjMatrix, out cam.InvViewProjMatrix);
                        cam.Frustum = Frustum.FromViewProjection(in cam.ViewProjMatrix);
                    }
                    else
                    {
                        cam.ShakenPosition = cam.Position;
                    }
                }
            }

            // 4. Particles & Emitters (shift Position + PrevPosition + live particles for both WorldSpace==1 and WorldSpace==0)
            if (world.Particles.Emitters != null && world.Particles.EmitterAlive != null)
            {
                for (int s = 0; s < world.Particles.EmitterCapacity; s++)
                {
                    if (world.Particles.EmitterAlive[s] == 0)
                    {
                        continue;
                    }

                    ref ParticleEmitterData em = ref world.Particles.Emitters[s];
                    if ((em.LayerMask & worldLayerMask) == 0u)
                    {
                        continue;
                    }

                    em.Position += shiftOffset;
                    em.PrevPosition += shiftOffset;
                }

                if (world.Particles.ParticleCount > 0
                    && world.Particles.EmitterSlot != null
                    && world.Particles.PosX != null
                    && world.Particles.PosY != null
                    && world.Particles.PosZ != null)
                {
                    for (int p = 0; p < world.Particles.ParticleCount; p++)
                    {
                        ushort slot = world.Particles.EmitterSlot[p];
                        if ((int)slot < world.Particles.EmitterCapacity
                            && world.Particles.EmitterAlive[slot] != 0
                            && (world.Particles.Emitters[slot].LayerMask & worldLayerMask) != 0u)
                        {
                            world.Particles.PosX[p] += shiftOffset.X;
                            world.Particles.PosY[p] += shiftOffset.Y;
                            world.Particles.PosZ[p] += shiftOffset.Z;
                        }
                    }
                }
            }

            // 5. Rig2D Instances (shift PrevEntityPos to avoid spring impulse + shift WorldPositionTarget IK overrides)
            if (world.Rigs.Instances != null)
            {
                for (int i = 0; i < world.Rigs.InstanceCount; i++)
                {
                    ref Rig2DInstanceData inst = ref world.Rigs.Instances[i];
                    if ((inst.LayerMask & worldLayerMask) == 0u)
                    {
                        continue;
                    }

                    if (inst.HasPrevEntityPos != 0)
                    {
                        inst.PrevEntityPos += shiftOffset;
                    }

                    if (inst.OverrideSliceCount > 0 && world.Rigs.BoneOverrides != null)
                    {
                        int start = inst.OverrideSliceStart;
                        int end = start + inst.OverrideSliceCount;
                        if (start >= 0 && end <= world.Rigs.OverridePool.TotalCapacity)
                        {
                            for (int ov = start; ov < end; ov++)
                            {
                                ref Rig2DBoneOverride bo = ref world.Rigs.BoneOverrides[ov];
                                if (bo.Mode == Rig2DBoneOverrideMode.WorldPositionTarget)
                                {
                                    bo.SetWorldTargetX += shiftOffset.X;
                                    bo.SetWorldTargetY += shiftOffset.Y;
                                    bo.SetWorldTargetZ += shiftOffset.Z;
                                }
                            }
                        }
                    }
                }
            }

            // 6. Active Tweens (shift TransformPosition ONLY on shifted roots + CameraPosition ONLY on world cameras)
            if (world.Tweens.ActiveCount > 0 && world.Tweens.Dense != null)
            {
                for (int i = 0; i < world.Tweens.ActiveCount; i++)
                {
                    ref TweenData tw = ref world.Tweens.Dense[i];
                    if (tw.TargetKind == TweenTargetKind.TransformPosition)
                    {
                        if (rootFlags == null)
                        {
                            continue;
                        }

                        int d = TransformSystem.GetDenseIndex(in world.Transforms, new EntityId(tw.TargetHandleRaw));
                        if (d >= 0 && world.Transforms.Depth[d] == 0 && (rootFlags[d] & RootFlagShifted) != 0)
                        {
                            tw.StartValue = new Vec4(
                                tw.StartValue.X + shiftOffset.X,
                                tw.StartValue.Y + shiftOffset.Y,
                                tw.StartValue.Z + shiftOffset.Z,
                                tw.StartValue.W);
                            tw.EndValue = new Vec4(
                                tw.EndValue.X + shiftOffset.X,
                                tw.EndValue.Y + shiftOffset.Y,
                                tw.EndValue.Z + shiftOffset.Z,
                                tw.EndValue.W);
                        }
                    }
                    else if (tw.TargetKind == TweenTargetKind.CameraPosition)
                    {
                        if (world.Cameras.Slots == null || world.Cameras.Alive == null || world.Cameras.Generations == null)
                        {
                            continue;
                        }

                        CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, new CameraHandle(tw.TargetHandleRaw));
                        if (cam != null && (cam->LayerMask & worldLayerMask) != 0u)
                        {
                            tw.StartValue = new Vec4(
                                tw.StartValue.X + shiftOffset.X,
                                tw.StartValue.Y + shiftOffset.Y,
                                tw.StartValue.Z + shiftOffset.Z,
                                tw.StartValue.W);
                            tw.EndValue = new Vec4(
                                tw.EndValue.X + shiftOffset.X,
                                tw.EndValue.Y + shiftOffset.Y,
                                tw.EndValue.Z + shiftOffset.Z,
                                tw.EndValue.W);
                        }
                    }
                }
            }
        }
        finally
        {
            tempArena.Rollback(mark);
        }

        return shiftedTransforms;
    }

    /// <summary>
    /// Atomically shifts EngineWorld render/view subsystems AND SceneLighting (ShadowCenter plus all active point lights
    /// where PointLightPos.W &gt; 0f; inactive point lights stay untouched). Zero GC allocations.
    /// </summary>
    public static int ShiftRenderOrigin(
        ref EngineWorld world,
        ref SceneLighting lighting,
        Vec3 shiftOffset,
        ref LinearArena tempArena,
        uint worldLayerMask = DefaultWorldLayerMask)
    {
        if (!float.IsFinite(shiftOffset.X) || !float.IsFinite(shiftOffset.Y) || !float.IsFinite(shiftOffset.Z))
        {
            return 0;
        }

        if (shiftOffset.X == 0f && shiftOffset.Y == 0f && shiftOffset.Z == 0f)
        {
            return 0;
        }

        int shifted = ShiftRenderOrigin(ref world, shiftOffset, ref tempArena, worldLayerMask);

        lighting.ShadowCenter += shiftOffset;
        if (lighting.PointLightPos0.W > 0f)
        {
            lighting.PointLightPos0 = new Vec4(lighting.PointLightPos0.X + shiftOffset.X, lighting.PointLightPos0.Y + shiftOffset.Y, lighting.PointLightPos0.Z + shiftOffset.Z, lighting.PointLightPos0.W);
        }

        if (lighting.PointLightPos1.W > 0f)
        {
            lighting.PointLightPos1 = new Vec4(lighting.PointLightPos1.X + shiftOffset.X, lighting.PointLightPos1.Y + shiftOffset.Y, lighting.PointLightPos1.Z + shiftOffset.Z, lighting.PointLightPos1.W);
        }

        if (lighting.PointLightPos2.W > 0f)
        {
            lighting.PointLightPos2 = new Vec4(lighting.PointLightPos2.X + shiftOffset.X, lighting.PointLightPos2.Y + shiftOffset.Y, lighting.PointLightPos2.Z + shiftOffset.Z, lighting.PointLightPos2.W);
        }

        if (lighting.PointLightPos3.W > 0f)
        {
            lighting.PointLightPos3 = new Vec4(lighting.PointLightPos3.X + shiftOffset.X, lighting.PointLightPos3.Y + shiftOffset.Y, lighting.PointLightPos3.Z + shiftOffset.Z, lighting.PointLightPos3.W);
        }

        return shifted;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ClassifyEntityRoot(
        in TransformTable transforms,
        byte* rootFlags,
        EntityId entity,
        uint componentLayerMask,
        uint worldLayerMask)
    {
        int d = TransformSystem.GetDenseIndex(in transforms, entity);
        if (d < 0)
        {
            return;
        }

        int rootDense = ResolveRootDenseIndexByDense(in transforms, d);
        if (rootDense >= 0)
        {
            if ((componentLayerMask & worldLayerMask) != 0u)
            {
                rootFlags[rootDense] |= RootFlagHasWorld;
            }
            else
            {
                rootFlags[rootDense] |= RootFlagHasNonWorld;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ResolveRootDenseIndexByDense(in TransformTable transforms, int denseIdx)
    {
        int cur = denseIdx;
        int maxSteps = transforms.Count;
        int steps = 0;
        while (steps < maxSteps)
        {
            EntityId parent = transforms.Parent[cur];
            if (!parent.IsValid)
            {
                return cur;
            }

            int pd = TransformSystem.GetDenseIndex(in transforms, parent);
            if (pd < 0)
            {
                return cur;
            }

            cur = pd;
            steps++;
        }
        return cur;
    }
}
