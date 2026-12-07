using System;
using System.Buffers.Text;
using System.IO;
using BringEngine.Assets;
using BringEngine.Assets.Data;
using BringEngine.Assets.Gltf;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Rendering;
using BringEngine.Simulation.Animation;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Input;
using BringEngine.Simulation.Particles;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.Scenes;
using BringEngine.Simulation.Tween;
using BringEngine.Simulation.Ui;
using BringEngine.Simulation.World;
using ShowcaseGame.Simulation;

namespace ShowcaseGame.View;

/// <summary>
/// Pure Data + Systems presentation layer for ShowcaseGame ("Bring Arena").
/// Reads GameSimState + SimEventQueue to sync 3D glTF models, 2D sprites in 3D,
/// animated/tweened/shadered SDF text, SoA particles, custom hologram shader, and multi-cameras.
/// </summary>
public static unsafe class GameViewSystems
{
    // =========================================================================
    // TITLE SCENE (Single)
    // =========================================================================

    public static void OnTitleLoad(ref SceneContext ctx)
    {
        ref GameViewState v = ref ctx.GetUserData<GameViewState>();
        ref EngineWorld w = ref ctx.WorldRef;
        SceneId sc = ctx.Scene;
        v.Mode = 0;
        v.TitleOrbitAngle = 0f;

        // Floor
        var floorEnt = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, floorEnt, Vec3.Zero);
        RenderComponentSystem.AddMeshRenderer(
            ref w.RenderComponents, floorEnt,
            AssetSystem.FindMesh(in w.Assets, StringId.Hash("title_floor_mesh")),
            AssetSystem.FindMaterial(in w.Assets, StringId.Hash("title_floor_mat")), sc);

        // Central glowing holographic energy core (uses custom hologram_energy.hlsl shader!)
        GltfHandle coreGltf = AssetSystem.FindGltf(in w.Assets, StringId.Hash("models/energy_core"));
        v.TitleCoreEntity = GltfLoader.Instantiate(ref w, ref ctx.AllocatorsRef.Scratch, coreGltf, new Vec3(0, 0.35f, 0), Quat.Identity, new Vec3(1.25f, 1.25f, 1.25f), sc);
        ApplyHologramShaderToGltf(ref w, coreGltf, v.HologramShader, sc);

        // Hero Mech & Sentinel Showcase ring
        GltfHandle heroGltf = AssetSystem.FindGltf(in w.Assets, StringId.Hash("models/hero_mech"));
        GltfHandle sentGltf = AssetSystem.FindGltf(in w.Assets, StringId.Hash("models/sentinel_crystal"));
        GltfLoader.Instantiate(ref w, ref ctx.AllocatorsRef.Scratch, heroGltf, new Vec3(-3.0f, 0f, 1.8f), Quat.FromAxisAngle(Vec3.UnitY, 2.75f), new Vec3(1.2f, 1.2f, 1.2f), sc);
        GltfLoader.Instantiate(ref w, ref ctx.AllocatorsRef.Scratch, sentGltf, new Vec3(3.1f, 0.1f, 1.4f), Quat.FromAxisAngle(Vec3.UnitY, -0.5f), new Vec3(1.1f, 1.1f, 1.1f), sc);

        // Unity-style 2D animated rune sprite flat on the 3D floor under the core
        TextureHandle sheet = AssetSystem.FindTexture(in w.Assets, StringId.Hash("arcade_sheet"));
        v.TitleRuneEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.TitleRuneEntity, new Vec3(0, 0.04f, 0), Quat.FromAxisAngle(Vec3.UnitX, -DetMath.HalfPi), Vec3.One);
        v.TitleRuneSprite = RenderComponentSystem.AddSprite(ref w.RenderComponents, new SpriteData
        {
            Entity = v.TitleRuneEntity,
            OwnerScene = sc,
            Texture = sheet,
            Size = new Vec2(5.2f, 5.2f),
            Pivot = new Vec2(0.5f, 0.5f),
            UvRect = new Vec4(0f, 0.5f, 0.25f, 0.5f),
            Color = new ColorF(0.25f, 0.9f, 1f, 0.9f),
            LayerMask = 1u,
            Billboard = SpriteBillboardMode.None,
            BlendMode = SpriteBlendMode.Additive,
            DepthTest = 1,
            Visible = 1,
        });
        SpriteAnimClipHandle runeClip = AnimationSystem.RegisterSpriteClip(ref w.Animations, new SpriteAnimClipData
        {
            Name = StringId.Hash("title_rune"),
            StartFrame = 4,
            FrameCount = 4,
            Columns = 4,
            Rows = 2,
            Fps = 6f,
            Loop = 1,
        });
        v.TitleRuneAnim = AnimationSystem.AddSpritePlayer(ref w.Animations, v.TitleRuneEntity, runeClip, sc);
        AnimationSystem.BindSpritePlayer(ref w.Animations, v.TitleRuneAnim, v.TitleRuneSprite);

        // Giant 3D Animated & Shadered SDF Title Text (sourced from cold immutable StringTable!)
        FontHandle font = AssetSystem.FindFont(in w.Assets, StringId.Hash("main_font"));
        var titleEnt = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, titleEnt, new Vec3(0, 4.35f, 0));
        var titleTd = RenderComponentSystem.DefaultWorldText(titleEnt, font, GameContent.Strings.Get(GameContent.TitleHeadingKey), sc);
        titleTd.FontScale = 0.026f;
        titleTd.Color = ColorF.Cyan;
        titleTd.SecondaryColor = ColorF.Gold;
        titleTd.OutlineColor = new ColorF(0.05f, 0.04f, 0.14f, 1f);
        titleTd.OutlineWidth = 0.14f;
        titleTd.GlowColor = ColorF.Cyan;
        titleTd.GlowIntensity = 1.10f;
        titleTd.AnimFlags = TextAnimFlags.Wave | TextAnimFlags.Rainbow | TextAnimFlags.GlowPulse | TextAnimFlags.ShineSweep;
        titleTd.AnimAmplitude = 0.16f;
        RenderComponentSystem.AddText(ref w.RenderComponents, in titleTd);

        // Subtitle with Typewriter tween!
        var subEnt = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, subEnt, new Vec3(0, 3.05f, 1.2f));
        var subTd = RenderComponentSystem.DefaultWorldText(subEnt, font, GameContent.Strings.Get(GameContent.TitlePromptKey), sc);
        subTd.FontScale = 0.0125f;
        subTd.Color = ColorF.Gold;
        subTd.SecondaryColor = ColorF.White;
        subTd.OutlineWidth = 0.13f;
        subTd.GlowColor = ColorF.Gold;
        subTd.GlowIntensity = 0.7f;
        subTd.AnimFlags = TextAnimFlags.Bounce | TextAnimFlags.Typewriter | TextAnimFlags.GlowPulse;
        subTd.AnimAmplitude = 0.05f;
        subTd.TypewriterProgress = 0f;
        v.SubtitleText = RenderComponentSystem.AddText(ref w.RenderComponents, in subTd);
        TweenSystem.TextTypewriter(ref w.Tweens, v.SubtitleText, 0f, 1f, 0.9f, EaseType.OutQuad, scene: sc);

        // Ambient golden embers emitter (uses packed vfx/radial_glow atlas region with fallback)
        TryResolveGlowSprite(in w.Assets, out TextureHandle glow, out Vec4 glowUv);
        var em = ParticleSystem.DefaultEmitter(new Vec3(0, 0.2f, 0), seed: 101);
        em.Texture = glow;
        em.BaseUvRect = glowUv;
        em.Shape = ParticleShape.CircleXZ;
        em.ShapeExtents = new Vec3(5.5f, 0f, 5.5f);
        em.EmitRate = 45f;
        em.SpeedMin = 0.8f;
        em.SpeedMax = 2.2f;
        em.Gravity = new Vec3(0, 0.5f, 0);
        em.StartColor = ColorF.Cyan;
        em.EndColor = new ColorF(1f, 0.75f, 0.2f, 0f);
        em.LifetimeMin = 1.2f;
        em.LifetimeMax = 2.4f;
        var emH = ParticleSystem.CreateEmitter(ref w.Particles, in em, sc);
        ParticleSystem.Burst(ref w.Particles, emH, 50);

        // Orbit Camera (handle-safe setter, zero raw CameraData*!)
        v.TitleCamera = CameraSystem.CreatePerspective(ref w.Cameras, new Vec3(0, 4.2f, 10.5f), new Vec3(0, 1.9f, 0), 50f, 0.1f, 120f, sc);
        CameraSystem.SetClearColor(ref w.Cameras, v.TitleCamera, new ColorF(0.04f, 0.05f, 0.10f, 1f));

        // Dynamic Title point lights (Post-FX disabled on Title)
        v.Lighting = SceneLighting.Default;
        v.Lighting.SetPointLight(0, new Vec3(0, 2.2f, 0), 12f, ColorF.Cyan, 2.6f);
        v.Lighting.SetPointLight(1, new Vec3(-3.5f, 2.0f, 2.5f), 8f, ColorF.Blue, 1.6f);
        v.Lighting.SetPointLight(2, new Vec3(3.5f, 2.0f, 2.0f), 8f, ColorF.Magenta, 1.8f);
        v.PostFx = PostFxSettings.Disabled;
    }

    public static void OnTitleViewSync(ref SceneContext ctx)
    {
        ref GameViewState v = ref ctx.GetUserData<GameViewState>();
        ref EngineWorld w = ref ctx.WorldRef;

        v.TitleOrbitAngle += ctx.DeltaTime * 0.42f;
        CameraSystem.SetPositionAndTarget(
            ref w.Cameras,
            v.TitleCamera,
            new Vec3(DetMath.Sin(v.TitleOrbitAngle) * 10.2f, 4.1f + DetMath.Sin(v.TitleOrbitAngle * 2f) * 0.4f, DetMath.Cos(v.TitleOrbitAngle) * 10.2f),
            new Vec3(0f, 2.0f, 0f));

        // Spin energy core (TitleRuneSprite UV is updated automatically via AnimationSystem.BindSpritePlayer!)
        TransformSystem.SetLocalRotation(ref w.Transforms, v.TitleCoreEntity, Quat.FromAxisAngle(Vec3.UnitY, v.TitleOrbitAngle * 2.2f));

        if (w.Input.IsKeyPressed(KeyCode.Return) || w.Input.IsKeyPressed(KeyCode.Space))
        {
            v.RequestStartArena = 1;
        }
    }

    // =========================================================================
    // ARENA GAMEPLAY SCENE (Single)
    // =========================================================================

    public static void OnArenaLoad(ref SceneContext ctx)
    {
        ref GameViewState v = ref ctx.GetUserData<GameViewState>();
        ref EngineWorld w = ref ctx.WorldRef;
        SceneId sc = ctx.Scene;
        v.Mode = 1;
        v.ArenaSceneId = sc;
        v.LastConsumedEventSeq = v.Sim->EventWriteSeq;

        // Clear view handle tables
        for (int i = 0; i < GameSimState.MaxEnemies; i++)
        {
            v.EnemyEntities[i] = EntityId.Invalid;
            v.EnemyHpBarEntities[i] = EntityId.Invalid;
            v.EnemyHpBars[i] = SpriteHandle.Invalid;
        }
        for (int i = 0; i < GameSimState.MaxProjectiles; i++)
        {
            v.ProjEntities[i] = EntityId.Invalid;
            v.ProjSprites[i] = SpriteHandle.Invalid;
        }
        for (int i = 0; i < GameSimState.MaxPickups; i++)
        {
            v.PickupEntities[i] = EntityId.Invalid;
            v.PickupSprites[i] = SpriteHandle.Invalid;
            v.PickupSpriteAnims[i] = SpriteAnimPlayerHandle.Invalid;
        }
        for (int i = 0; i < GameViewState.MaxFloatingTexts; i++)
        {
            v.FloatingTexts[i] = default;
        }

        // 1. Checkered PBR Arena Floor
        var floorEnt = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, floorEnt, Vec3.Zero);
        RenderComponentSystem.AddMeshRenderer(
            ref w.RenderComponents, floorEnt,
            AssetSystem.FindMesh(in w.Assets, StringId.Hash("arena_floor_mesh")),
            AssetSystem.FindMaterial(in w.Assets, StringId.Hash("arena_floor_mat")), sc);

        // 2. Load authored lighting & Post-FX preset (assets/looks/arena.look.json) with graceful fallback
        string lookPath = Path.Combine(GameAssets.LooksDir, "arena.look.json");
        if (LookDataSystem.TryLoadFromFile(lookPath, out LookPresetData arenaLook, out _))
        {
            LookDataSystem.ApplyTo(in arenaLook, out v.Lighting, out v.PostFx);
        }
        else
        {
            v.Lighting = SceneLighting.Default;
            v.Lighting.SetPointLight(0, new Vec3(0, 2.5f, -5.0f), 14f, ColorF.Cyan, 3.0f);
            v.Lighting.SetPointLight(1, new Vec3(-7f, 2.5f, 4f), 10f, ColorF.Magenta, 1.5f);
            v.Lighting.SetPointLight(2, new Vec3(7f, 2.5f, 4f), 10f, ColorF.Gold, 1.5f);
            v.PostFx = PostFxSettings.Disabled;
        }

        // 3. Load authored stage (assets/scenes/arena.blevel.json): pillars, energy core, VFX, point lights, camera, markers
        v.CoreEntity = EntityId.Invalid;
        v.CoreMaterial = MaterialHandle.Invalid;
        v.ArenaCamera = CameraHandle.Invalid;
        Vec3 corePos = new Vec3(0f, 0.25f, -5.0f);
        bool loadedAuthoredArena = false;

        ArenaMarker scratchMark = ctx.AllocatorsRef.Scratch.SaveMarker();
        try
        {
            string levelPath = Path.Combine(GameAssets.ScenesDir, "arena.blevel.json");
            if (LevelDataSystem.TryLoadFromFile(levelPath, ref ctx.AllocatorsRef.Scratch, out LevelAssetData level, out _))
            {
                EntityId* objEntities = level.ObjectCount > 0
                    ? ctx.AllocatorsRef.Scratch.Alloc<EntityId>(level.ObjectCount, 16)
                    : null;
                LevelDataSystem.InstantiateVisuals(
                    ref w,
                    in level,
                    sc,
                    ref v.Lighting,
                    ref ctx.AllocatorsRef.Scratch,
                    objEntities,
                    level.ObjectCount,
                    baseDir: GameAssets.BaseDir);

                if (LevelDataSystem.TryFindMarker(in level, StringId.Hash("core_anchor"), out LevelMarkerData coreMarker))
                {
                    corePos = coreMarker.Position;
                }

                StringId coreObjId = StringId.Hash("energy_core");
                for (int i = 0; i < level.ObjectCount; i++)
                {
                    if (level.Objects[i].Id == coreObjId && objEntities != null && objEntities[i].IsValid)
                    {
                        v.CoreEntity = objEntities[i];
                        break;
                    }
                }

                v.ArenaCamera = FindScenePerspectiveCamera(in w.Cameras, sc);
                loadedAuthoredArena = true;
            }
        }
        finally
        {
            ctx.AllocatorsRef.Scratch.Rollback(scratchMark);
        }

        GltfHandle coreGltf = AssetSystem.FindGltf(in w.Assets, StringId.Hash("models/energy_core"));
        if (!loadedAuthoredArena)
        {
            // Procedural fallback when arena.blevel.json is absent
            GltfHandle pillarGltf = AssetSystem.FindGltf(in w.Assets, StringId.Hash("models/arena_pillar"));
            for (int i = 0; i < 8; i++)
            {
                float ang = i * (DetMath.TwoPi / 8f) + 0.39f;
                Vec3 p = new Vec3(DetMath.Cos(ang) * 11.4f, 2.1f, DetMath.Sin(ang) * 11.4f);
                GltfLoader.Instantiate(ref w, ref ctx.AllocatorsRef.Scratch, pillarGltf, p, Quat.FromAxisAngle(Vec3.UnitY, -ang), Vec3.One, sc);
            }

            v.CoreEntity = GltfLoader.Instantiate(ref w, ref ctx.AllocatorsRef.Scratch, coreGltf, corePos, Quat.Identity, new Vec3(0.95f, 0.95f, 0.95f), sc);
        }

        if (v.CoreEntity.IsValid)
        {
            v.CoreMaterial = ApplyHologramShaderToGltf(ref w, coreGltf, v.HologramShader, sc);
        }

        // 4. Unity-style 2D animated floor rune sprite anchored under core_anchor marker
        TextureHandle sheet = AssetSystem.FindTexture(in w.Assets, StringId.Hash("arcade_sheet"));
        v.FloorRuneEntity = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, v.FloorRuneEntity, new Vec3(corePos.X, 0.04f, corePos.Z), Quat.FromAxisAngle(Vec3.UnitX, -DetMath.HalfPi), Vec3.One);
        v.FloorRuneSprite = RenderComponentSystem.AddSprite(ref w.RenderComponents, new SpriteData
        {
            Entity = v.FloorRuneEntity,
            OwnerScene = sc,
            Texture = sheet,
            Size = new Vec2(4.4f, 4.4f),
            Pivot = new Vec2(0.5f, 0.5f),
            UvRect = new Vec4(0f, 0.5f, 0.25f, 0.5f),
            Color = new ColorF(0.2f, 0.95f, 1f, 0.85f),
            LayerMask = 1u,
            Billboard = SpriteBillboardMode.None,
            BlendMode = SpriteBlendMode.Additive,
            DepthTest = 1,
            Visible = 1,
        });
        SpriteAnimClipHandle runeClip = AnimationSystem.RegisterSpriteClip(ref w.Animations, new SpriteAnimClipData
        {
            Name = StringId.Hash("arena_rune"),
            StartFrame = 4,
            FrameCount = 4,
            Columns = 4,
            Rows = 2,
            Fps = 7f,
            Loop = 1,
        });
        v.FloorRuneAnim = AnimationSystem.AddSpritePlayer(ref w.Animations, v.FloorRuneEntity, runeClip, sc);
        AnimationSystem.BindSpritePlayer(ref w.Animations, v.FloorRuneAnim, v.FloorRuneSprite);

        v.PickupStarClip = AnimationSystem.RegisterSpriteClip(ref w.Animations, new SpriteAnimClipData
        {
            Name = StringId.Hash("pickup_star"),
            StartFrame = 0,
            FrameCount = 4,
            Columns = 4,
            Rows = 2,
            Fps = 8f,
            Loop = 1,
        });

        // 5. Player Skinned Animated Hero Mech (from bundles/common.bpack canonical key)
        GltfHandle heroGltf = AssetSystem.FindGltf(in w.Assets, StringId.Hash("models/hero_mech"));
        v.PlayerEntity = GltfLoader.Instantiate(ref w, ref ctx.AllocatorsRef.Scratch, heroGltf, v.Sim->PlayerPos.ToVec3(), Quat.Identity, Vec3.One, sc);

        // 6. Particle Emitters (Player trail, Ambient embers, authored assets/vfx/hit_spark.vfx.json, Kill explosions)
        TryResolveGlowSprite(in w.Assets, out TextureHandle glow, out Vec4 glowUv);

        var trailCfg = ParticleSystem.DefaultEmitter(Vec3.Zero, seed: 201);
        trailCfg.FollowEntity = v.PlayerEntity;
        trailCfg.Texture = glow;
        trailCfg.BaseUvRect = glowUv;
        trailCfg.EmitRate = 38f;
        trailCfg.Shape = ParticleShape.Sphere;
        trailCfg.ShapeExtents = new Vec3(0.25f, 0.25f, 0.25f);
        trailCfg.Gravity = new Vec3(0, 1.2f, 0);
        trailCfg.SpeedMin = 0.3f;
        trailCfg.SpeedMax = 1.0f;
        trailCfg.StartColor = ColorF.Cyan;
        trailCfg.EndColor = new ColorF(0.1f, 0.3f, 1f, 0f);
        trailCfg.StartSizeMin = 0.22f;
        trailCfg.StartSizeMax = 0.35f;
        v.PlayerTrailEmitter = ParticleSystem.CreateEmitter(ref w.Particles, in trailCfg, sc);

        var ambCfg = ParticleSystem.DefaultEmitter(new Vec3(0, 0.2f, 0), seed: 202);
        ambCfg.Texture = glow;
        ambCfg.BaseUvRect = glowUv;
        ambCfg.Shape = ParticleShape.CircleXZ;
        ambCfg.ShapeExtents = new Vec3(10.5f, 0, 10.5f);
        ambCfg.EmitRate = 25f;
        ambCfg.Gravity = new Vec3(0, 0.8f, 0);
        ambCfg.SpeedMin = 0.4f;
        ambCfg.SpeedMax = 1.2f;
        ambCfg.LifetimeMin = 1.4f;
        ambCfg.LifetimeMax = 2.8f;
        ambCfg.StartColor = new ColorF(0.4f, 0.9f, 1f, 0.85f);
        ambCfg.EndColor = new ColorF(1f, 0.8f, 0.3f, 0f);
        v.AmbientEmbersEmitter = ParticleSystem.CreateEmitter(ref w.Particles, in ambCfg, sc);

        string hitSparkPath = Path.Combine(GameAssets.VfxDir, "hit_spark.vfx.json");
        if (VfxDataSystem.TryLoadFromFile(hitSparkPath, out VfxPresetData hitPreset, out _))
        {
            hitPreset.InitialBurst = 0;
            v.BurstHitEmitter = VfxDataSystem.SpawnEmitter(ref w, in hitPreset, Vec3.Zero, sc);
        }
        else
        {
            var hitCfg = ParticleSystem.DefaultEmitter(Vec3.Zero, seed: 203);
            hitCfg.Texture = glow;
            hitCfg.BaseUvRect = glowUv;
            hitCfg.EmitRate = 0f;
            hitCfg.Shape = ParticleShape.Sphere;
            hitCfg.ShapeExtents = new Vec3(0.2f, 0.2f, 0.2f);
            hitCfg.SpreadAngleRad = DetMath.Pi;
            hitCfg.SpeedMin = 3.5f;
            hitCfg.SpeedMax = 8.5f;
            hitCfg.StartColor = ColorF.Gold;
            hitCfg.EndColor = new ColorF(1f, 0.2f, 0.1f, 0f);
            v.BurstHitEmitter = ParticleSystem.CreateEmitter(ref w.Particles, in hitCfg, sc);
        }

        var killCfg = ParticleSystem.DefaultEmitter(Vec3.Zero, seed: 204);
        killCfg.Texture = glow;
        killCfg.BaseUvRect = glowUv;
        killCfg.EmitRate = 0f;
        killCfg.Shape = ParticleShape.Sphere;
        killCfg.ShapeExtents = new Vec3(0.2f, 0.2f, 0.2f);
        killCfg.SpreadAngleRad = DetMath.Pi;
        killCfg.SpeedMin = 4.5f;
        killCfg.SpeedMax = 11.5f;
        killCfg.StartSizeMin = 0.35f;
        killCfg.StartSizeMax = 0.65f;
        killCfg.StartColor = ColorF.Magenta;
        killCfg.EndColor = new ColorF(0.2f, 0.95f, 1f, 0f);
        v.BurstKillEmitter = ParticleSystem.CreateEmitter(ref w.Particles, in killCfg, sc);

        // 7. Main 3D Follow Camera with Smooth Damping & Trauma Shake (reuses authored arena_camera when present)
        if (!v.ArenaCamera.IsValid)
        {
            v.ArenaCamera = CameraSystem.CreatePerspective(ref w.Cameras, new Vec3(0, 11.5f, 13.5f), Vec3.Zero, 52f, 0.1f, 150f, sc, depthOrder: 0);
            CameraSystem.SetClearColor(ref w.Cameras, v.ArenaCamera, new ColorF(0.04f, 0.06f, 0.11f, 1f));
        }

        CameraSystem.SetFollowTarget(ref w.Cameras, v.ArenaCamera, v.PlayerEntity, new Vec3(0f, 10.5f, 12.0f), new Vec3(0f, 0.8f, -1.5f), followDamping: 6.5f);
    }

    public static void OnArenaViewSync(ref SceneContext ctx)
    {
        ref GameViewState v = ref ctx.GetUserData<GameViewState>();
        ref EngineWorld w = ref ctx.WorldRef;
        ref GameSimState sim = ref *v.Sim;
        SceneId sc = ctx.Scene;

        // 1. Sync Player transform + follow light
        Vec3 pPos = sim.PlayerPos.ToVec3();
        TransformSystem.SetLocalPosition(ref w.Transforms, v.PlayerEntity, pPos);
        TransformSystem.SetLocalRotation(ref w.Transforms, v.PlayerEntity, Quat.FromAxisAngle(Vec3.UnitY, -sim.PlayerYaw.ToFloat()));
        v.Lighting.SetPointLight(3, pPos + new Vec3(0, 2.2f, 0), 9f, ColorF.Cyan, 2.0f);

        // Spin central hologram core (FloorRuneSprite UV is driven automatically via AnimationSystem.BindSpritePlayer!)
        if (v.CoreEntity.IsValid)
        {
            TransformSystem.SetLocalRotation(ref w.Transforms, v.CoreEntity, Quat.FromAxisAngle(Vec3.UnitY, w.TotalTime * 1.4f));
        }

        // 2. Sync Enemies (skinned glTF models + 3D billboarded 2D health bar sprites!)
        GltfHandle chaserGltf = AssetSystem.FindGltf(in w.Assets, StringId.Hash("models/sentinel_crystal"));
        GltfHandle orbitalGltf = AssetSystem.FindGltf(in w.Assets, StringId.Hash("models/orbital_sentinel"));
        TextureHandle whiteTex = AssetSystem.FindTexture(in w.Assets, StringId.Hash("white"));

        for (int i = 0; i < GameSimState.MaxEnemies; i++)
        {
            if (sim.EnemyAlive[i] != 0)
            {
                Vec3 ePos = sim.EnemyPos[i].ToVec3();
                if (!v.EnemyEntities[i].IsValid)
                {
                    GltfHandle g = sim.EnemyKind[i] == 0 ? chaserGltf : orbitalGltf;
                    v.EnemyEntities[i] = GltfLoader.Instantiate(ref w, ref ctx.AllocatorsRef.Scratch, g, ePos, Quat.Identity, Vec3.One, sc);

                    // Pop-in scale tween via universal TweenSystem!
                    TweenSystem.TweenTransformScale(ref w.Tweens, v.EnemyEntities[i], new Vec3(0.1f, 0.1f, 0.1f), Vec3.One, 0.28f, EaseType.OutBack, scene: sc);

                    // 2D Health Bar Sprite floating in 3D space above enemy!
                    var hbEnt = EntitySystem.Spawn(ref w.Entities, sc);
                    TransformSystem.Add(ref w.Transforms, hbEnt, ePos + new Vec3(0, 2.35f, 0));
                    v.EnemyHpBarEntities[i] = hbEnt;
                    v.EnemyHpBars[i] = RenderComponentSystem.AddSprite(ref w.RenderComponents, new SpriteData
                    {
                        Entity = hbEnt,
                        OwnerScene = sc,
                        Texture = whiteTex,
                        Size = new Vec2(1.25f, 0.16f),
                        Pivot = new Vec2(0.5f, 0.5f),
                        Color = ColorF.Green,
                        LayerMask = 1u,
                        Billboard = SpriteBillboardMode.CylindricalY,
                        BlendMode = SpriteBlendMode.AlphaBlend,
                        DepthTest = 1,
                        Visible = 1,
                    });
                }

                TransformSystem.SetLocalPosition(ref w.Transforms, v.EnemyEntities[i], ePos);
                TransformSystem.SetLocalRotation(ref w.Transforms, v.EnemyEntities[i], Quat.FromAxisAngle(Vec3.UnitY, sim.EnemyAngle[i].ToFloat()));

                // Update 3D health bar sprite via handle-safe setters (zero raw SpriteData*!)
                TransformSystem.SetLocalPosition(ref w.Transforms, v.EnemyHpBarEntities[i], ePos + new Vec3(0, 2.35f, 0));
                float frac = DetMath.Clamp01(sim.EnemyHp[i].ToFloat() / DetMath.Max(1f, sim.EnemyMaxHp[i].ToFloat()));
                RenderComponentSystem.SetSpriteSize(ref w.RenderComponents, v.EnemyHpBars[i], new Vec2(1.25f * frac, 0.16f));
                RenderComponentSystem.SetSpriteColor(ref w.RenderComponents, v.EnemyHpBars[i], ColorF.Lerp(ColorF.Red, ColorF.Green, frac));
                RenderComponentSystem.SetSpriteCustomParams(ref w.RenderComponents, v.EnemyHpBars[i], new Vec4(0f, sim.EnemyHitFlash[i].ToFloat(), 0f, 0f));
            }
            else if (v.EnemyEntities[i].IsValid)
            {
                // Destroy visual entities cleanly
                EngineWorldSystem.DestroyEntity(ref w, v.EnemyEntities[i]);
                EngineWorldSystem.DestroyEntity(ref w, v.EnemyHpBarEntities[i]);
                v.EnemyEntities[i] = EntityId.Invalid;
                v.EnemyHpBarEntities[i] = EntityId.Invalid;
                v.EnemyHpBars[i] = SpriteHandle.Invalid;
            }
        }

        // 3. Sync Projectiles (Glowing 2D sprites in 3D space using packed vfx/radial_glow region!)
        TryResolveGlowSprite(in w.Assets, out TextureHandle glowTex, out Vec4 projUvRect);
        for (int i = 0; i < GameSimState.MaxProjectiles; i++)
        {
            if (sim.ProjAlive[i] != 0)
            {
                Vec3 pos = sim.ProjPos[i].ToVec3();
                if (!v.ProjEntities[i].IsValid)
                {
                    var pe = EntitySystem.Spawn(ref w.Entities, sc);
                    TransformSystem.Add(ref w.Transforms, pe, pos);
                    v.ProjEntities[i] = pe;
                    v.ProjSprites[i] = RenderComponentSystem.AddSprite(ref w.RenderComponents, new SpriteData
                    {
                        Entity = pe,
                        OwnerScene = sc,
                        Texture = glowTex,
                        Size = new Vec2(0.72f, 0.72f),
                        Pivot = new Vec2(0.5f, 0.5f),
                        UvRect = projUvRect,
                        Color = new ColorF(0.3f, 0.95f, 1.0f, 1f),
                        LayerMask = 1u,
                        Billboard = SpriteBillboardMode.Spherical,
                        BlendMode = SpriteBlendMode.Additive,
                        DepthTest = 1,
                        Visible = 1,
                    });
                }
                TransformSystem.SetLocalPosition(ref w.Transforms, v.ProjEntities[i], pos);
            }
            else if (v.ProjEntities[i].IsValid)
            {
                EngineWorldSystem.DestroyEntity(ref w, v.ProjEntities[i]);
                v.ProjEntities[i] = EntityId.Invalid;
                v.ProjSprites[i] = SpriteHandle.Invalid;
            }
        }

        // 4. Sync Crystal Pickups (Animated 2D sprite-sheet stars bound directly via BindSpritePlayer!)
        TextureHandle sheetTex = AssetSystem.FindTexture(in w.Assets, StringId.Hash("arcade_sheet"));
        for (int i = 0; i < GameSimState.MaxPickups; i++)
        {
            if (sim.PickupAlive[i] != 0)
            {
                Vec3 pos = sim.PickupPos[i].ToVec3();
                pos.Y = 0.85f + DetMath.Sin(sim.PickupBobPhase[i].ToFloat()) * 0.25f;

                if (!v.PickupEntities[i].IsValid)
                {
                    var ke = EntitySystem.Spawn(ref w.Entities, sc);
                    TransformSystem.Add(ref w.Transforms, ke, pos);
                    v.PickupEntities[i] = ke;
                    v.PickupSprites[i] = RenderComponentSystem.AddSprite(ref w.RenderComponents, new SpriteData
                    {
                        Entity = ke,
                        OwnerScene = sc,
                        Texture = sheetTex,
                        Size = new Vec2(0.95f, 0.95f),
                        Pivot = new Vec2(0.5f, 0.5f),
                        UvRect = new Vec4(0, 0, 0.25f, 0.5f),
                        Color = ColorF.Gold,
                        LayerMask = 1u,
                        Billboard = SpriteBillboardMode.Spherical,
                        BlendMode = SpriteBlendMode.Additive,
                        DepthTest = 1,
                        Visible = 1,
                    });
                    v.PickupSpriteAnims[i] = AnimationSystem.AddSpritePlayer(ref w.Animations, ke, v.PickupStarClip, sc);
                    AnimationSystem.BindSpritePlayer(ref w.Animations, v.PickupSpriteAnims[i], v.PickupSprites[i]);
                }

                TransformSystem.SetLocalPosition(ref w.Transforms, v.PickupEntities[i], pos);
            }
            else if (v.PickupEntities[i].IsValid)
            {
                EngineWorldSystem.DestroyEntity(ref w, v.PickupEntities[i]);
                v.PickupEntities[i] = EntityId.Invalid;
                v.PickupSprites[i] = SpriteHandle.Invalid;
                v.PickupSpriteAnims[i] = SpriteAnimPlayerHandle.Invalid;
            }
        }

        // 5. Consume Simulation Events via monotonic ring cursor (never mutates sim, 0 GC formatting!)
        ulong writeSeq = sim.EventWriteSeq;
        if (v.LastConsumedEventSeq > writeSeq)
        {
            v.LastConsumedEventSeq = 0;
        }

        if (writeSeq - v.LastConsumedEventSeq > (ulong)GameSimState.EventRingCapacity)
        {
            v.LastConsumedEventSeq = writeSeq - (ulong)GameSimState.EventRingCapacity;
        }

        Span<byte> utf8Buf = stackalloc byte[32];

        while (v.LastConsumedEventSeq < writeSeq)
        {
            SimEvent ev = sim.Events[(uint)(v.LastConsumedEventSeq & GameSimState.EventRingMask)];
            v.LastConsumedEventSeq++;
            switch (ev.Kind)
            {
                case SimEventKind.EnemyHit:
                    ParticleSystem.BurstAt(ref w.Particles, v.BurstHitEmitter, ev.Position, 16);
                    SpawnFloatingText(ref v, ref w, sc, ev.Position, FormatPrefixedInt(utf8Buf, "-"u8, ev.Value, default), ColorF.Gold, TextAnimFlags.Bounce | TextAnimFlags.ScalePop);
                    break;

                case SimEventKind.EnemyKilled:
                    ParticleSystem.BurstAt(ref w.Particles, v.BurstKillEmitter, ev.Position, 45);
                    CameraSystem.AddTrauma(ref w.Cameras, v.ArenaCamera, 0.35f);
                    SpawnFloatingText(ref v, ref w, sc, ev.Position + new Vec3(0, 0.5f, 0), FormatPrefixedInt(utf8Buf, "+"u8, ev.Value, "!"u8), ColorF.Cyan, TextAnimFlags.Bounce | TextAnimFlags.Rainbow | TextAnimFlags.GlowPulse);
                    break;

                case SimEventKind.CrystalCollected:
                    ParticleSystem.BurstAt(ref w.Particles, v.BurstHitEmitter, ev.Position, 20);
                    SpawnFloatingText(ref v, ref w, sc, ev.Position, FormatPrefixedInt(utf8Buf, "+"u8, ev.Value, default), ColorF.Green, TextAnimFlags.Wave);
                    break;

                case SimEventKind.PlayerDashed:
                    ParticleSystem.BurstAt(ref w.Particles, v.BurstKillEmitter, ev.Position + new Vec3(0, 0.8f, 0), 28);
                    CameraSystem.AddTrauma(ref w.Cameras, v.ArenaCamera, 0.2f);
                    var f1 = TweenSystem.TweenCameraFov(ref w.Tweens, v.ArenaCamera, 52f, 60f, 0.10f, EaseType.OutQuad, sc);
                    var f2 = TweenSystem.TweenCameraFov(ref w.Tweens, v.ArenaCamera, 60f, 52f, 0.25f, EaseType.OutCubic, sc);
                    TweenSystem.Chain(ref w.Tweens, f1, f2);
                    break;

                case SimEventKind.PlayerDamaged:
                    CameraSystem.AddTrauma(ref w.Cameras, v.ArenaCamera, 0.65f);
                    SpawnFloatingText(ref v, ref w, sc, ev.Position + new Vec3(0, 2f, 0), FormatPrefixedInt(utf8Buf, "-"u8, ev.Value, " HP"u8), ColorF.Red, TextAnimFlags.Shake);
                    break;

                case SimEventKind.WaveAdvanced:
                    SpawnFloatingText(ref v, ref w, sc, ev.Position, FormatPrefixedInt(utf8Buf, "WAVE "u8, ev.Value, "!"u8), ColorF.Gold, TextAnimFlags.Wave | TextAnimFlags.Rainbow | TextAnimFlags.GlowPulse);
                    break;
            }
        }

        // 6. Expire floating 3D SDF texts
        for (int i = 0; i < GameViewState.MaxFloatingTexts; i++)
        {
            if (v.FloatingTexts[i].Alive == 0)
            {
                continue;
            }

            v.FloatingTexts[i].LifeRemaining -= ctx.DeltaTime;
            if (v.FloatingTexts[i].LifeRemaining <= 0f)
            {
                EngineWorldSystem.DestroyEntity(ref w, v.FloatingTexts[i].Entity);
                v.FloatingTexts[i] = default;
            }
        }

        if (w.Input.IsKeyPressed(KeyCode.Num1))
        {
            v.RequestReturnTitle = 1;
        }
    }

    // =========================================================================
    // ADDITIVE HUD SCENE (Immediate-Mode UiSystem + Cold StringTable — ZERO Raw Pointers!)
    // =========================================================================

    public static void OnHudLoad(ref SceneContext ctx)
    {
        ref GameViewState v = ref ctx.GetUserData<GameViewState>();
        ref EngineWorld w = ref ctx.WorldRef;
        SceneId sc = ctx.Scene;
        v.HudSceneId = sc;

        // Secondary 2D Orthographic UI Overlay Camera (renders AFTER 3D world, DepthOrder = 100!)
        v.HudCamera = CameraSystem.CreateOrthographicUI(ref w.Cameras, 1280f, 720f, sc, depthOrder: 100, layerMask: 1u << 31);

        v.HudFont = AssetSystem.FindFont(in w.Assets, StringId.Hash("main_font"));
        TextureHandle white = AssetSystem.FindTexture(in w.Assets, StringId.Hash("white"));
        v.HudUi = UiContext.Create(
            ref ctx.SceneArenaRef,
            white,
            defaultFont: v.HudFont,
            maxNodes: 64,
            maxWidgets: 64,
            frameTextBytes: 4096,
            uiLayerMask: 1u << 31,
            baseOrderInLayer: 10);
        v.HudUiInitialized = 1;

        // Load declarative 9-slice HUD shell (assets/ui/hud_shell.ui.json) with graceful fallback
        v.HudLayout = default;
        v.HudLayoutState = default;
        v.HasHudLayout = 0;
        string hudPath = Path.Combine(GameAssets.UiDir, "hud_shell.ui.json");
        if (UiLayoutSystem.TryLoadFromFile(hudPath, ref ctx.SceneArenaRef, out v.HudLayout, out _))
        {
            v.HudLayoutState = UiLayoutSystem.CreateState(ref ctx.SceneArenaRef, in v.HudLayout);
            v.HasHudLayout = 1;
        }
    }

    public static void OnHudUnload(ref SceneContext ctx)
    {
        ref GameViewState v = ref ctx.GetUserData<GameViewState>();
        v.HudUi = default;
        v.HudLayout = default;
        v.HudLayoutState = default;
        v.HudUiInitialized = 0;
        v.HasHudLayout = 0;
        v.HudSceneId = SceneId.Invalid;
        v.HudCamera = CameraHandle.Invalid;
    }

    public static void OnHudViewSync(ref SceneContext ctx)
    {
        ref GameViewState v = ref ctx.GetUserData<GameViewState>();
        if (v.HudUiInitialized == 0)
        {
            return;
        }

        ref EngineWorld w = ref ctx.WorldRef;
        ref GameSimState sim = ref *v.Sim;

        UiSystem.BeginFrame(ref v.HudUi, in w.Input, 1280f, 720f, ctx.DeltaTime);

        Span<char> scoreBuf = stackalloc char[128];
        ReadOnlySpan<char> scoreSpan = scoreBuf.TryWrite($"SCORE: {sim.Score}   WAVE: {sim.Wave}   COMBO x{sim.Combo}", out int scoreLen)
            ? scoreBuf.Slice(0, scoreLen)
            : ReadOnlySpan<char>.Empty;
        float hpFrac = DetMath.Clamp01(sim.PlayerHp.ToFloat() / DetMath.Max(1f, sim.PlayerMaxHp.ToFloat()));

        if (v.HasHudLayout != 0)
        {
            // Render authored assets/ui/hud_shell.ui.json (9-slice ui/hud_panel) with 0 GC per frame!
            UiLayoutSystem.SetText(ref v.HudLayoutState, StringId.Hash("hud_score"), scoreSpan);
            UiLayoutSystem.SetProgress(ref v.HudLayoutState, StringId.Hash("hud_hp_bar"), hpFrac);
            UiLayoutSystem.SetText(ref v.HudLayoutState, StringId.Hash("hud_controls_text"), GameContent.Strings.Get(GameContent.HudControlsKey));
            UiLayoutSystem.Render(ref v.HudUi, in v.HudLayout, ref v.HudLayoutState, in w.Input, in w.Assets);
        }
        else
        {
            // Immediate-mode fallback when hud_shell.ui.json is absent
            UiStyle topCard = UiStyle.DefaultPanel(new ColorF(0.04f, 0.06f, 0.11f, 0.88f));
            topCard.Anchor = UiAnchor.TopLeft;
            topCard.AnchorOffset = new Vec2(16f, -16f);
            topCard.Padding = UiEdges.Symmetric(14f, 10f);
            topCard.Gap = 8f;
            topCard.BlockPointer = 0;
            UiSystem.BeginContainer(ref v.HudUi, StringId.Hash("hud_top_card"), in topCard);
            {
                UiStyle scoreStyle = UiStyle.DefaultLabel(v.HudFont, 0.50f, ColorF.Gold);
                UiSystem.Label(ref v.HudUi, StringId.Hash("hud_score"), scoreSpan, in scoreStyle, in w.Assets);

                UiStyle hpBarStyle = UiStyle.DefaultProgressBar();
                hpBarStyle.Width = UiSize.Fixed(248f);
                hpBarStyle.Height = UiSize.Fixed(18f);
                hpBarStyle.BackgroundColor = new ColorF(0.05f, 0.07f, 0.13f, 1.0f);
                hpBarStyle.AccentColor = ColorF.Lerp(ColorF.Red, ColorF.Cyan, hpFrac);
                UiSystem.ProgressBar(ref v.HudUi, StringId.Hash("hud_hp_bar"), hpFrac, in hpBarStyle);
            }
            UiSystem.EndContainer(ref v.HudUi);

            UiStyle ctrlBar = UiStyle.DefaultPanel(new ColorF(0.04f, 0.06f, 0.11f, 0.94f));
            ctrlBar.Anchor = UiAnchor.BottomLeft;
            ctrlBar.AnchorOffset = new Vec2(14f, 10f);
            ctrlBar.Padding = UiEdges.Symmetric(12f, 6f);
            ctrlBar.BlockPointer = 0;
            UiSystem.BeginContainer(ref v.HudUi, StringId.Hash("hud_controls_bar"), in ctrlBar);
            {
                UiStyle ctrlLabel = UiStyle.DefaultLabel(v.HudFont, 0.34f, ColorF.White);
                UiSystem.Label(ref v.HudUi, StringId.Hash("hud_controls_text"), GameContent.Strings.Get(GameContent.HudControlsKey), in ctrlLabel, in w.Assets);
            }
            UiSystem.EndContainer(ref v.HudUi);
        }

        UiSystem.EndFrameAndLayout(ref v.HudUi, in w.Input);
        UiSystem.SyncToWorld(ref v.HudUi, ref w, ctx.Scene);
    }

    // =========================================================================
    // HELPERS (Handle-Safe — Zero Raw Component/Material Pointers!)
    // =========================================================================

    private static void TryResolveGlowSprite(in AssetRegistry assets, out TextureHandle texture, out Vec4 uvRect)
    {
        if (AssetSystem.TryFindSpriteRegion(in assets, StringId.Hash("vfx/radial_glow"), out SpriteRegionData region))
        {
            texture = region.AtlasTexture;
            uvRect = region.UvRect;
            return;
        }

        texture = AssetSystem.FindTexture(in assets, StringId.Hash("radial_glow"));
        uvRect = new Vec4(0f, 0f, 1f, 1f);
    }

    private static CameraHandle FindScenePerspectiveCamera(in CameraTable cameras, SceneId scene)
    {
        for (int i = 0; i < cameras.Capacity; i++)
        {
            if (cameras.Alive[i] != 0 &&
                cameras.Slots[i].OwnerScene == scene &&
                cameras.Slots[i].Projection == CameraProjection.Perspective)
            {
                return cameras.Slots[i].Handle;
            }
        }

        return CameraHandle.Invalid;
    }

    private static MaterialHandle ApplyHologramShaderToGltf(ref EngineWorld w, GltfHandle gltf, ShaderHandle holoShader, SceneId sc)
    {
        if (!AssetSystem.TryGetGltfPrimaryMaterial(in w.Assets, gltf, out MaterialHandle mh))
        {
            return MaterialHandle.Invalid;
        }

        AssetSystem.SetMaterialCustomShader(ref w.Assets, mh, holoShader);
        AssetSystem.SetMaterialAlphaMode(ref w.Assets, mh, MaterialAlphaMode.Blend);
        AssetSystem.SetMaterialCustomParams(ref w.Assets, mh, new Vec4(1.0f, 2.5f, 2.2f, 0f));

        // Handle-safe tween (auto-cancels cleanly if bundle unloads — zero raw pointer UAF risk!)
        TweenSystem.MaterialCustomParam(
            ref w.Tweens, mh, componentIndex: 0, 0.7f, 1.55f, 1.1f,
            EaseType.InOutSine, loopMode: TweenLoopMode.PingPong, loops: -1, scene: sc);
        return mh;
    }

    private static FixedString256 FormatPrefixedInt(
        Span<byte> buf, ReadOnlySpan<byte> prefix, int value, ReadOnlySpan<byte> suffix)
    {
        int pos = 0;
        if (prefix.Length <= buf.Length)
        {
            prefix.CopyTo(buf);
            pos += prefix.Length;
        }
        if (Utf8Formatter.TryFormat(value, buf.Slice(pos), out int written))
        {
            pos += written;
        }

        if (!suffix.IsEmpty && pos + suffix.Length <= buf.Length)
        {
            suffix.CopyTo(buf.Slice(pos));
            pos += suffix.Length;
        }
        return FixedString256.FromUtf8(buf.Slice(0, pos));
    }

    private static void SpawnFloatingText(
        ref GameViewState v, ref EngineWorld w, SceneId sc, Vec3 pos, in FixedString256 text, ColorF color, TextAnimFlags anim)
    {
        int slot = -1;
        for (int i = 0; i < GameViewState.MaxFloatingTexts; i++)
        {
            if (v.FloatingTexts[i].Alive == 0)
            {
                slot = i;
                break;
            }
        }

        if (slot < 0)
        {
            return;
        }

        FontHandle font = AssetSystem.FindFont(in w.Assets, StringId.Hash("main_font"));
        if (!font.IsValid)
        {
            return;
        }

        EntityId e = EntitySystem.Spawn(ref w.Entities, sc);
        TransformSystem.Add(ref w.Transforms, e, pos);

        var td = RenderComponentSystem.DefaultWorldText(e, font, ReadOnlySpan<char>.Empty, sc);
        td.Content = text;
        td.FontScale = 0.014f;
        td.Color = color;
        td.SecondaryColor = ColorF.White;
        td.OutlineWidth = 0.16f;
        td.GlowColor = color;
        td.GlowIntensity = 0.85f;
        td.AnimFlags = anim;
        td.AnimAmplitude = 0.14f;
        TextHandle th = RenderComponentSystem.AddText(ref w.RenderComponents, in td);

        // Animate floating upward + pop scale with universal TweenSystem!
        TweenSystem.TweenTransformPos(ref w.Tweens, e, pos, pos + new Vec3(0f, 1.85f, 0f), 0.95f, EaseType.OutCubic, scene: sc);
        TweenSystem.TweenTransformScale(ref w.Tweens, e, new Vec3(0.3f, 0.3f, 0.3f), new Vec3(1.15f, 1.15f, 1.15f), 0.25f, EaseType.OutBack, scene: sc);

        v.FloatingTexts[slot] = new FloatingTextSlot { Entity = e, Text = th, LifeRemaining = 0.95f, Alive = 1 };
    }
}
