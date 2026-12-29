using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using BringEngine.Assets;
using BringEngine.Assets.Compression;
using BringEngine.Assets.Fonts;
using BringEngine.Assets.Gltf;
using BringEngine.Assets.Packing;
using BringEngine.Assets.Textures;
using BringEngine.Audio;
using BringEngine.Core.Handles;
using BringEngine.Core.Math;
using BringEngine.Core.Memory;
using BringEngine.Core.Threading;
using BringEngine.Rendering;
using BringEngine.Rendering.Gpu;
using BringEngine.Rendering.Platform;
using BringEngine.Rendering.Shaders;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.RenderData;
using BringEngine.Simulation.World;
using SDL3;
using StbImageWriteSharp;

namespace BringEngine.Tests;

public static unsafe class AudioStreamingPbrPostFxTests
{
    // Real 0.15s 440Hz mono libvorbis-encoded OGG Vorbis sine fixture (3,823 bytes, -2.2 dBFS) for CI NVorbis coverage
    private const string EmbeddedOggSine440Base64 =
        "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";

    public static void RunAll(bool headlessOnly = false)
    {
        Console.WriteLine("=== Feature 4: Audio Streaming, 3D Spatial Mix, PBR Texture Maps & Post-FX ===");
        Assert.Run("AudioStreaming_WavMemoryFileBpack_LoopPauseFadeZeroGcZeroLeak", &TestAudioStreamingWavLifecycleAndZeroGc);
        Assert.Run("AudioStreaming_RealOggVorbis_DecodeLoopFileBpackAndZeroLeak", &TestAudioStreamingRealOggVorbisLifecycle);
        Assert.Run("AudioStreaming_ZeroByteRiffChunk_ShortTailEof_AndStopBusIsolation", &TestAudioStreamingSafetyAndBusStop);
        Assert.Run("AudioSystem_ComputeSpatialMix_DistanceRolloffStereoPanAndNaNSafety", &TestSpatialAudioMix);
        Assert.Run("GltfPbrMaps_AllMapsOmittedFactorDefaultsAndBrtxHeaderLinearity", &TestGltfPbrMapsAndBrtxLinearity);
        Assert.Run("BatchRenderer_PbrMultiMapBatching_And_ScissorOverflowGuards_Headless", &TestPbrMultiMapBatchingAndScissorGuards);
        if (!headlessOnly)
        {
            Assert.Run("GpuPbrMapsAndPostFx_HdrBloomToneMapAoCustom3SamplerUiBypassAndAtlasSync", &TestGpuPbrMapsAndPostFxEndToEnd);
        }
    }

    private static void TestAudioStreamingWavLifecycleAndZeroGc()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(2 * 1024 * 1024, 256 * 1024, 512 * 1024, 128 * 1024);
        string tempDir = Path.Combine(Path.GetTempPath(), "BringAudioStreamTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        AudioState* audio = null;

        try
        {
            audio = AudioSystem.Start(ref alloc.Persistent, AudioConfig.Headless);

            // Generate a 0.25s 440Hz mono sine WAV (12000 frames @ 48kHz)
            DecodedPcmData sine = WavDecoder.GenerateSineWave(440f, 0.25f, 48000, 0.6f, channels: 1);
            byte[] wavBytes = WavDecoder.EncodeWav16(sine.Samples, sine.FrameCount, sine.Channels, sine.SampleRate);
            WavDecoder.Free(ref sine);

            string rawDir = Path.Combine(tempDir, "raw");
            Directory.CreateDirectory(rawDir);
            string wavPath = Path.Combine(rawDir, "bgm.wav");
            File.WriteAllBytes(wavPath, wavBytes);

            string bpackPath = Path.Combine(tempDir, "audio.bpack");
            AssetPackBuilder.BuildPackFromDirectory(rawDir, bpackPath, PackCompressionMode.Lz4);

            // 1. Open looping music stream from memory
            AudioStreamParams musicParams = AudioStreamParams.Music(volume: 0.8f, loop: true, fadeInSeconds: 0.05f);
            AudioStreamHandle streamH = AudioSystem.OpenStreamFromMemory(audio, wavBytes, in musicParams);
            Assert.True(streamH.IsValid, "OpenStreamFromMemory returned valid handle");
            Assert.Equal(1, AudioSystem.GetActiveStreamCount(audio), "ActiveStreamCount == 1");
            Assert.True(AudioSystem.GetStreamState(audio, streamH) == AudioStreamState.Playing, "Stream starts Playing");

            float* mixBuf = stackalloc float[512 * 2];

            // Warmup & verify audio energy ramps up during fade-in
            AudioSystem.RenderMixFrames(audio, mixBuf, 512);
            float earlyPeak = ComputePeakAbs(mixBuf, 512 * 2);
            for (int i = 0; i < 6; i++)
            {
                AudioSystem.RenderMixFrames(audio, mixBuf, 512);
            }

            float steadyPeak = ComputePeakAbs(mixBuf, 512 * 2);
            Assert.True(steadyPeak > 0.35f, $"Stream steady peak ({steadyPeak}) should be audible");
            Assert.True(steadyPeak >= earlyPeak, "Fade-in peak should ramp up");

            // 2. Verify 0 GC allocations during hot RenderMixFrames + stream controls
            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 8; i++)
            {
                AudioSystem.SetStreamPan(audio, streamH, (i % 2 == 0) ? -0.5f : 0.5f);
                AudioSystem.SetStreamPitch(audio, streamH, 1.0f);
                AudioSystem.RenderMixFrames(audio, mixBuf, 512);
            }

            long gcAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, gcAfter - gcBefore, "Hot streaming RenderMixFrames & controls allocate 0 managed bytes");

            // 3. Pump past original 12000-frame duration to verify seamless looping
            AudioSystem.SetStreamPan(audio, streamH, 0f);
            for (int i = 0; i < 20; i++)
            {
                AudioSystem.PumpStreams(audio);
                AudioSystem.RenderMixFrames(audio, mixBuf, 512);
            }

            Assert.True(AudioSystem.GetStreamState(audio, streamH) == AudioStreamState.Playing, "Looping stream stays Playing past EOF");
            Assert.True(ComputePeakAbs(mixBuf, 512 * 2) > 0.35f, "Looping stream stays audible past EOF");

            // 4. Pause -> outputs silence
            AudioSystem.SetStreamPaused(audio, streamH, true);
            Assert.True(AudioSystem.GetStreamState(audio, streamH) == AudioStreamState.Paused, "Stream paused");
            AudioSystem.RenderMixFrames(audio, mixBuf, 512);
            Assert.Near(0f, ComputePeakAbs(mixBuf, 512 * 2), 1e-6f, "Paused stream mixes silence");
            AudioSystem.SetStreamPaused(audio, streamH, false);

            // 5. Fade out with stopWhenZero -> transitions to Finished
            AudioSystem.FadeStreamVolume(audio, streamH, 0f, 0.02f, stopWhenZero: true);
            for (int i = 0; i < 4; i++)
            {
                AudioSystem.RenderMixFrames(audio, mixBuf, 512);
            }

            Assert.True(AudioSystem.GetStreamState(audio, streamH) == AudioStreamState.Finished, "Faded-out stream finishes automatically");
            Assert.True(AudioSystem.CloseStream(audio, streamH), "CloseStream succeeds");
            Assert.True(!AudioSystem.CloseStream(audio, streamH), "Double CloseStream safely returns false");
            Assert.Equal(0, AudioSystem.GetActiveStreamCount(audio), "ActiveStreamCount back to 0");

            // 6. Open from file & .bpack RawBlob and verify non-looping finishes cleanly
            AudioStreamParams oneShot = AudioStreamParams.OneShot(AudioBus.Sfx, 1f, 1f, 0f);
            AudioStreamHandle fileStream = AudioSystem.OpenStreamFromFile(audio, wavPath, in oneShot);
            Assert.True(fileStream.IsValid, "OpenStreamFromFile valid");
            AudioStreamHandle packStream = AudioSystem.OpenStreamFromBpack(audio, bpackPath, StringId.Hash("bgm.wav"), ref alloc.Scratch, in oneShot);
            Assert.True(packStream.IsValid, "OpenStreamFromBpack valid");
            Assert.Equal(2, AudioSystem.GetActiveStreamCount(audio), "2 concurrent streams active");

            for (int i = 0; i < 35; i++)
            {
                AudioSystem.PumpStreams(audio);
                AudioSystem.RenderMixFrames(audio, mixBuf, 512);
            }

            Assert.True(AudioSystem.GetStreamState(audio, fileStream) == AudioStreamState.Finished, "Non-looping file stream finishes at EOF");
            Assert.True(AudioSystem.GetStreamState(audio, packStream) == AudioStreamState.Finished, "Non-looping bpack stream finishes at EOF");

            AudioSystem.Stop(audio);
            audio = null;
        }
        finally
        {
            if (audio != null)
            {
                AudioSystem.Stop(audio);
                audio = null;
            }

            alloc.Dispose();
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
            }
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after AudioStreaming tests");
        Assert.Equal(0L, NativeMemoryTracker.LiveBlocks, "Zero native blocks after AudioStreaming tests");
    }

    private static void TestAudioStreamingRealOggVorbisLifecycle()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(2 * 1024 * 1024, 256 * 1024, 512 * 1024, 128 * 1024);
        string tempDir = Path.Combine(Path.GetTempPath(), "BringOggStreamTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        AudioState* audio = null;

        try
        {
            byte[] oggBytes = Convert.FromBase64String(EmbeddedOggSine440Base64);
            string rawDir = Path.Combine(tempDir, "raw");
            Directory.CreateDirectory(rawDir);
            string oggPath = Path.Combine(rawDir, "theme.ogg");
            File.WriteAllBytes(oggPath, oggBytes);

            string bpackPath = Path.Combine(tempDir, "ogg_audio.bpack");
            AssetPackBuilder.BuildPackFromDirectory(rawDir, bpackPath, PackCompressionMode.Lz4);

            audio = AudioSystem.Start(ref alloc.Persistent, AudioConfig.Headless);
            float* mixBuf = stackalloc float[512 * 2];

            // 1. Open real OGG Vorbis from memory (Auto format sniffing -> OggS -> NVorbis)
            AudioStreamParams loopParams = AudioStreamParams.Music(volume: 0.9f, loop: true);
            AudioStreamHandle memOgg = AudioSystem.OpenStreamFromMemory(audio, oggBytes, in loopParams, AudioStreamFormat.Auto);
            Assert.True(memOgg.IsValid, "Real OGG Vorbis opened from memory");

            // Mix past original 0.15s duration (~7200 frames @ 48kHz) to verify seamless NVorbis SamplePosition=0 looping
            float maxPeak = 0f;
            float postLoopPeak = 0f;
            for (int i = 0; i < 24; i++)
            {
                AudioSystem.PumpStreams(audio);
                AudioSystem.RenderMixFrames(audio, mixBuf, 512);
                float p = ComputePeakAbs(mixBuf, 512 * 2);
                if (p > maxPeak)
                {
                    maxPeak = p;
                }

                if (i >= 18 && p > postLoopPeak)
                {
                    postLoopPeak = p;
                }
            }

            Assert.True(maxPeak > 0.25f, $"Real OGG Vorbis decoded audible sine energy (peak={maxPeak})");
            Assert.True(postLoopPeak > 0.25f, $"Looping OGG Vorbis stays audible past EOF (postLoopPeak={postLoopPeak})");
            Assert.True(AudioSystem.GetStreamState(audio, memOgg) == AudioStreamState.Playing, "Looping OGG remains Playing");
            Assert.True(AudioSystem.CloseStream(audio, memOgg), "Closed memory OGG stream");

            // 2. Open real OGG from disk & from .bpack RawBlob (non-looping) and confirm clean EOF completion
            AudioStreamParams oneShot = AudioStreamParams.OneShot(AudioBus.Music, 0.8f);
            AudioStreamHandle fileOgg = AudioSystem.OpenStreamFromFile(audio, oggPath, in oneShot, AudioStreamFormat.Ogg);
            AudioStreamHandle packOgg = AudioSystem.OpenStreamFromBpack(audio, bpackPath, StringId.Hash("theme.ogg"), ref alloc.Scratch, in oneShot);
            Assert.True(fileOgg.IsValid, "Real OGG opened from file");
            Assert.True(packOgg.IsValid, "Real OGG opened from .bpack");

            float bpackPeak = 0f;
            for (int i = 0; i < 24; i++)
            {
                AudioSystem.PumpStreams(audio);
                AudioSystem.RenderMixFrames(audio, mixBuf, 512);
                float p = ComputePeakAbs(mixBuf, 512 * 2);
                if (p > bpackPeak)
                {
                    bpackPeak = p;
                }
            }

            Assert.True(bpackPeak > 0.25f, $"File + bpack OGG decoded audible energy (peak={bpackPeak})");
            Assert.True(AudioSystem.GetStreamState(audio, fileOgg) == AudioStreamState.Finished, "Non-looping file OGG reached Finished");
            Assert.True(AudioSystem.GetStreamState(audio, packOgg) == AudioStreamState.Finished, "Non-looping bpack OGG reached Finished");

            AudioSystem.Stop(audio);
            audio = null;
        }
        finally
        {
            if (audio != null)
            {
                AudioSystem.Stop(audio);
                audio = null;
            }

            alloc.Dispose();
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
            }
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after real OGG Vorbis streaming tests");
        Assert.Equal(0L, NativeMemoryTracker.LiveBlocks, "Zero native blocks after real OGG Vorbis streaming tests");
    }

    private static void TestAudioStreamingSafetyAndBusStop()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(2 * 1024 * 1024, 256 * 1024, 512 * 1024, 128 * 1024);
        string tempDir = Path.Combine(Path.GetTempPath(), "BringAudioSafeTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        AudioState* audio = null;

        try
        {
            audio = AudioSystem.Start(ref alloc.Persistent, AudioConfig.Headless);

            // 1. Corrupt inputs cleanly rejected
            byte[] fakeOgg = new byte[] { (byte)'O', (byte)'g', (byte)'g', (byte)'S', 0, 1, 2, 3, 4, 5, 6, 7 };
            byte[] fakeWav = new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0, 0, 0, 0, (byte)'W', (byte)'A', (byte)'V', (byte)'E' };
            byte[] garbage = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };

            AudioStreamParams mp = AudioStreamParams.Music();
            Assert.True(!AudioSystem.OpenStreamFromMemory(audio, fakeOgg, in mp).IsValid, "Corrupt OGG rejected safely");
            Assert.True(!AudioSystem.OpenStreamFromMemory(audio, fakeWav, in mp).IsValid, "Corrupt WAV rejected safely");
            Assert.True(!AudioSystem.OpenStreamFromMemory(audio, garbage, in mp).IsValid, "Unknown format rejected safely");
            Assert.True(!AudioSystem.OpenStreamFromFile(audio, "nonexistent_stream_file_xyz.ogg", in mp).IsValid, "Missing file rejected safely");

            // 2. Regression D3 (AUD-03): WAV with 0-byte JUNK chunk before fmt + exact 1024 constant samples (D2 tail check)
            byte[] zeroJunkWav = BuildConstantWav16WithZeroByteJunk(frameCount: 1024, sampleValue: 0.5f, sampleRate: 48000);
            AudioStreamParams shortOneShot = AudioStreamParams.OneShot(AudioBus.Sfx, 1f, 1f, 0f);
            AudioStreamHandle shortH = AudioSystem.OpenStreamFromMemory(audio, zeroJunkWav, in shortOneShot);
            Assert.True(shortH.IsValid, "WAV containing 0-byte JUNK chunk opens cleanly");

            float* mixBuf = stackalloc float[512 * 2];
            AudioSystem.RenderMixFrames(audio, mixBuf, 512);
            Assert.Near(0.5f, mixBuf[0], 0.01f, "First 512 frames mixed at 0.5");
            Assert.Near(0.5f, mixBuf[511 * 2], 0.01f, "Frame 511 mixed at 0.5");

            AudioSystem.RenderMixFrames(audio, mixBuf, 512);
            Assert.Near(0.5f, mixBuf[0], 0.01f, "Tail block start mixed at 0.5");
            Assert.Near(0.5f, mixBuf[511 * 2], 0.01f, "Exact final frame 1023 preserved before EOF");

            AudioSystem.RenderMixFrames(audio, mixBuf, 64);
            Assert.True(AudioSystem.GetStreamState(audio, shortH) == AudioStreamState.Finished, "Short stream finishes cleanly after exact tail");
            AudioSystem.CloseStream(audio, shortH);

            // 3. StopBus closes matching file-backed streams cleanly outside SpinLock
            string wavPath = Path.Combine(tempDir, "file_stream.wav");
            File.WriteAllBytes(wavPath, zeroJunkWav);
            AudioStreamHandle musicH = AudioSystem.OpenStreamFromFile(audio, wavPath, AudioStreamParams.Music());
            AudioStreamHandle sfxH = AudioSystem.OpenStreamFromFile(audio, wavPath, AudioStreamParams.Ambient());
            Assert.True(musicH.IsValid && sfxH.IsValid, "Both file streams opened");
            Assert.Equal(2, AudioSystem.GetActiveStreamCount(audio), "2 streams active");

            AudioSystem.StopBus(audio, AudioBus.Sfx);
            Assert.True(AudioSystem.GetStreamState(audio, sfxH) == AudioStreamState.Inactive, "Sfx stream closed by StopBus(Sfx)");
            Assert.True(AudioSystem.GetStreamState(audio, musicH) == AudioStreamState.Playing, "Music stream unaffected by StopBus(Sfx)");
            Assert.Equal(1, AudioSystem.GetActiveStreamCount(audio), "1 stream remains active");

            AudioSystem.StopAll(audio);
            Assert.Equal(0, AudioSystem.GetActiveStreamCount(audio), "StopAll closes remaining streams");

            AudioSystem.Stop(audio);
            audio = null;
        }
        finally
        {
            if (audio != null)
            {
                AudioSystem.Stop(audio);
                audio = null;
            }

            alloc.Dispose();
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
            }
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after AudioStreaming safety tests");
    }

    private static void TestSpatialAudioMix()
    {
        Vec3 listener = Vec3.Zero;
        Vec3 right = Vec3.UnitX;

        AudioSystem.ComputeSpatialMix(listener, right, Vec3.Zero, 2f, 20f, out float vol0, out float pan0);
        Assert.Near(1f, vol0, 1e-5f, "Coincident source has unity volume");
        Assert.Near(0f, pan0, 1e-5f, "Coincident source has center pan");

        AudioSystem.ComputeSpatialMix(listener, right, new Vec3(11f, 0f, 0f), 2f, 20f, out float volR, out float panR);
        Assert.Near(0.25f, volR, 1e-4f, "Midpoint quadratic rolloff == 0.25");
        Assert.Near(1f, panR, 1e-5f, "Source directly right has pan +1");

        AudioSystem.ComputeSpatialMix(listener, right, new Vec3(-1.5f, 0f, 0f), 2f, 20f, out float volL, out float panL);
        Assert.Near(1f, volL, 1e-5f, "Within minDist has unity volume");
        Assert.Near(-1f, panL, 1e-5f, "Source directly left has pan -1");

        AudioSystem.ComputeSpatialMix(listener, right, new Vec3(0f, 0f, 25f), 2f, 20f, out float volFar, out float panFar);
        Assert.Near(0f, volFar, 1e-5f, "Beyond maxDist is silent");
        Assert.Near(0f, panFar, 1e-5f, "Directly ahead has center pan");

        // Regression D4: NaN & +Infinity positions must output silence (0f), never blast 1f or leak NaN pan!
        AudioSystem.ComputeSpatialMix(listener, right, new Vec3(float.NaN, 0f, 0f), 2f, 20f, out float volNan, out float panNan);
        Assert.Near(0f, volNan, 1e-6f, "NaN sourcePos outputs silence (0f)");
        Assert.Near(0f, panNan, 1e-6f, "NaN sourcePos outputs center pan (0f)");

        AudioSystem.ComputeSpatialMix(listener, right, new Vec3(float.PositiveInfinity, 0f, 0f), 2f, 20f, out float volInf, out float panInf);
        Assert.Near(0f, volInf, 1e-6f, "+Inf sourcePos outputs silence (0f)");
        Assert.Near(0f, panInf, 1e-6f, "+Inf sourcePos outputs center pan (0f)");

        AudioSystem.ComputeSpatialMix(listener, new Vec3(float.PositiveInfinity, 0f, 0f), new Vec3(5f, 0f, 0f), 2f, 20f, out float volInfR, out float panInfR);
        Assert.True(float.IsFinite(volInfR) && volInfR > 0f, "Finite source with +Inf listenerRight still computes finite volume");
        Assert.True(float.IsFinite(panInfR) && panInfR >= -1f && panInfR <= 1f, "+Inf listenerRight never leaks NaN pan");
    }

    private static void TestGltfPbrMapsAndBrtxLinearity()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 512 * 1024, 2 * 1024 * 1024, 256 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 128, 64);

        try
        {
            byte[] pngBase = EncodeSolidPng4x4(220, 180, 140, 255);
            byte[] pngNormal = EncodeSolidPng4x4(128, 128, 255, 255);
            byte[] pngMr = EncodeSolidPng4x4(0, 128, 200, 255);
            byte[] pngOcc = EncodeSolidPng4x4(180, 180, 180, 255);
            byte[] pngEmissive = EncodeSolidPng4x4(255, 100, 50, 255);

            byte[] triBin = new byte[36];
            float[] verts = { 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f };
            Buffer.BlockCopy(verts, 0, triBin, 0, 36);

            // Includes 2nd material "OmittedFactorsMat" with metallicRoughnessTexture and omitted metallicFactor/roughnessFactor (glTF 2.0 default = 1.0!)
            string gltfJson = $$"""
            {
              "asset": { "version": "2.0" },
              "buffers": [ { "uri": "data:application/octet-stream;base64,{{Convert.ToBase64String(triBin)}}", "byteLength": 36 } ],
              "bufferViews": [ { "buffer": 0, "byteOffset": 0, "byteLength": 36 } ],
              "accessors": [ { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" } ],
              "images": [
                { "uri": "data:image/png;base64,{{Convert.ToBase64String(pngBase)}}" },
                { "uri": "data:image/png;base64,{{Convert.ToBase64String(pngNormal)}}" },
                { "uri": "data:image/png;base64,{{Convert.ToBase64String(pngMr)}}" },
                { "uri": "data:image/png;base64,{{Convert.ToBase64String(pngOcc)}}" },
                { "uri": "data:image/png;base64,{{Convert.ToBase64String(pngEmissive)}}" }
              ],
              "textures": [
                { "source": 0 },
                { "source": 1 },
                { "source": 2 },
                { "source": 3 },
                { "source": 4 }
              ],
              "materials": [
                {
                  "name": "FullPbrMat",
                  "pbrMetallicRoughness": {
                    "baseColorFactor": [1, 1, 1, 1],
                    "baseColorTexture": { "index": 0 },
                    "metallicFactor": 0.85,
                    "roughnessFactor": 0.35,
                    "metallicRoughnessTexture": { "index": 2 }
                  },
                  "normalTexture": { "index": 1, "scale": 1.5 },
                  "occlusionTexture": { "index": 3, "strength": 0.6 },
                  "emissiveFactor": [1, 0.5, 0.25],
                  "emissiveTexture": { "index": 4 }
                },
                {
                  "name": "OmittedFactorsMat",
                  "pbrMetallicRoughness": {
                    "metallicRoughnessTexture": { "index": 2 }
                  }
                }
              ],
              "meshes": [ { "primitives": [ { "attributes": { "POSITION": 0 }, "material": 0 } ] } ],
              "nodes": [ { "mesh": 0 } ],
              "scenes": [ { "nodes": [ 0 ] } ],
              "scene": 0
            }
            """;

            byte[] gltfBytes = Encoding.UTF8.GetBytes(gltfJson);
            BundleId bundleId = BundleId.Create(1, 1);

            GltfHandle gh = GltfLoader.LoadFromMemory(
                gltfBytes, null, ref bundleArena, ref alloc.Scratch,
                ref world.Assets, ref world.Animations, bundleId, StringId.Hash("pbr_test"));
            Assert.True(gh.IsValid, "glTF with all 5 PBR maps loaded");

            MaterialHandle matH = AssetSystem.FindMaterial(in world.Assets, StringId.Hash("FullPbrMat"));
            MaterialAssetData* mat = AssetSystem.TryGetMaterial(in world.Assets, matH);
            Assert.True(mat != null, "Material FullPbrMat registered");
            Assert.True(mat->BaseColorTexture.IsValid, "BaseColorTexture valid");
            Assert.True(mat->NormalTexture.IsValid, "NormalTexture valid");
            Assert.True(mat->MetallicRoughnessTexture.IsValid, "MetallicRoughnessTexture valid");
            Assert.True(mat->OcclusionTexture.IsValid, "OcclusionTexture valid");
            Assert.True(mat->EmissiveTexture.IsValid, "EmissiveTexture valid");
            Assert.Near(1.5f, mat->NormalScale, 1e-4f, "NormalScale parsed == 1.5");
            Assert.Near(0.6f, mat->OcclusionStrength, 1e-4f, "OcclusionStrength parsed == 0.6");

            // Regression D1: glTF 2.0 omitted metallicFactor / roughnessFactor default to 1.0 when metallicRoughnessTexture is bound!
            MaterialHandle omittedH = AssetSystem.FindMaterial(in world.Assets, StringId.Hash("OmittedFactorsMat"));
            MaterialAssetData* omittedMat = AssetSystem.TryGetMaterial(in world.Assets, omittedH);
            Assert.True(omittedMat != null, "OmittedFactorsMat registered");
            Assert.Near(1.0f, omittedMat->MetallicFactor, 1e-4f, "Omitted metallicFactor defaults to 1.0 with MR texture");
            Assert.Near(1.0f, omittedMat->RoughnessFactor, 1e-4f, "Omitted roughnessFactor defaults to 1.0 with MR texture");

            Assert.Equal((byte)1, AssetSystem.TryGetTexture(in world.Assets, mat->BaseColorTexture)->Srgb, "BaseColor is sRGB");
            Assert.Equal((byte)1, AssetSystem.TryGetTexture(in world.Assets, mat->EmissiveTexture)->Srgb, "Emissive is sRGB");
            Assert.Equal((byte)0, AssetSystem.TryGetTexture(in world.Assets, mat->NormalTexture)->Srgb, "Normal map is linear");
            Assert.Equal((byte)0, AssetSystem.TryGetTexture(in world.Assets, mat->MetallicRoughnessTexture)->Srgb, "MetallicRoughness map is linear");
            Assert.Equal((byte)0, AssetSystem.TryGetTexture(in world.Assets, mat->OcclusionTexture)->Srgb, "Occlusion map is linear");

            // Regression D14: Directly verify embedded BrtxHeader.Flags inside the recompressed GLB (non-vacuous!)
            string tempDir = Path.Combine(Path.GetTempPath(), "BringPbrGlbTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string gltfPath = Path.Combine(tempDir, "pbr.gltf");
                File.WriteAllBytes(gltfPath, gltfBytes);
                byte[] brtxGlb = PackCompressionSystem.BuildSelfContainedGlbFromFile(gltfPath, TextureCompressionPolicy.Auto);

                bool[] expectedSrgb = { true, false, false, false, true };
                AssertGlbEmbeddedBrtxSrgbFlags(brtxGlb, expectedSrgb);
            }
            finally
            {
                try
                {
                    Directory.Delete(tempDir, recursive: true);
                }
                catch
                {
                }
            }
        }
        finally
        {
            bundleArena.Dispose();
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after PBR glTF tests");
    }

    private static void TestPbrMultiMapBatchingAndScissorGuards()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(4 * 1024 * 1024, 1 * 1024 * 1024, 1 * 1024 * 1024, 128 * 1024);
        var bundleArena = LinearArena.Create(1 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 128, 64);

        try
        {
            BundleId bId = BundleId.Create(1, 1);
            var boxSpec = GlbBuilder.CreateBoxSpec(Vec3.One, ColorF.White);
            byte[] boxGlb = GlbBuilder.BuildGlb(in boxSpec, includeDemoAnimation: false);
            GltfHandle boxGltf = GltfLoader.LoadFromMemory(boxGlb, null, ref bundleArena, ref alloc.Scratch, ref world.Assets, ref world.Animations, bId, StringId.Hash("cube"));
            MeshHandle cubeMesh = AssetSystem.TryGetGltf(in world.Assets, boxGltf)->Primitives[0].Mesh;
            AssetSystem.TryGetMesh(in world.Assets, cubeMesh)->GpuSlot = 0;
            AssetSystem.TryGetMesh(in world.Assets, cubeMesh)->GpuSlotGen = 1u;

            TextureHandle baseTex = TextureLoader.CreateSolidColor(Color32.White, ref bundleArena, ref world.Assets, bId, StringId.Hash("albedo"));
            TextureHandle normA = TextureLoader.CreateSolidColor(new Color32(128, 128, 255, 255), ref bundleArena, ref world.Assets, bId, StringId.Hash("normA"));
            TextureHandle normB = TextureLoader.CreateSolidColor(new Color32(160, 128, 255, 255), ref bundleArena, ref world.Assets, bId, StringId.Hash("normB"));
            AssetSystem.TryGetTexture(in world.Assets, baseTex)->GpuSlot = 1;
            AssetSystem.TryGetTexture(in world.Assets, baseTex)->GpuSlotGen = 1u;
            AssetSystem.TryGetTexture(in world.Assets, normA)->GpuSlot = 2;
            AssetSystem.TryGetTexture(in world.Assets, normA)->GpuSlotGen = 1u;
            AssetSystem.TryGetTexture(in world.Assets, normB)->GpuSlot = 3;
            AssetSystem.TryGetTexture(in world.Assets, normB)->GpuSlotGen = 1u;

            MaterialHandle matA = AssetSystem.RegisterMaterial(ref world.Assets, new MaterialAssetData
            {
                OwnerBundle = bId,
                Name = StringId.Hash("matA"),
                BaseColorFactor = ColorF.White,
                BaseColorTexture = baseTex,
                NormalTexture = normA,
                NormalScale = 1.2f,
                RoughnessFactor = 0.5f,
            });
            MaterialHandle matB = AssetSystem.RegisterMaterial(ref world.Assets, new MaterialAssetData
            {
                OwnerBundle = bId,
                Name = StringId.Hash("matB"),
                BaseColorFactor = ColorF.White,
                BaseColorTexture = baseTex,
                NormalTexture = normB,
                NormalScale = 1.2f,
                RoughnessFactor = 0.5f,
            });

            for (int i = 0; i < 3; i++)
            {
                EntityId e = EntitySystem.Spawn(ref world.Entities);
                TransformSystem.Add(ref world.Transforms, e, new Vec3((i - 1) * 2f, 0f, 0f));
                int mrIdx = RenderComponentSystem.AddMeshRenderer(
                    ref world.RenderComponents, e, cubeMesh, i < 2 ? matA : matB, default, ColorF.White, 1u, AnimPlayerHandle.Invalid);
                world.RenderComponents.MeshRenderers[mrIdx].CastShadow = 0;
            }

            TransformSystem.PropagateHierarchy(ref world.Transforms);
            CameraHandle camH = CameraSystem.CreatePerspective(ref world.Cameras, new Vec3(0f, 2f, 8f), Vec3.Zero);
            CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, 1280, 720);

            var shaders = new RenderShaderDefaults { Pbr = ShaderHandle.Create(0, 1) };
            SceneLighting lighting = SceneLighting.Default;
            lighting.ShadowsEnabled = 0;
            PostFxSettings postFx = PostFxSettings.Default;

            BatchRenderer.ExtractRenderPacket(in shaders, in world, in lighting, in postFx, ref alloc.Frame, ref alloc.Scratch, out RenderPacket packet);
            Assert.Equal(2, packet.Batches3D.Count, "Different NormalTexture splits into 2 batches while identical PBR maps merge");
            Assert.Equal(3, packet.Instances3D.Count, "All 3 instances extracted");
            Assert.Equal((byte)1, packet.PostFx.Enabled, "PostFx settings propagated onto RenderPacket");

            // Regression B6: TryComputeClipScissor huge off-screen coordinates must cull cleanly without (int) overflow UB!
            CameraData* cam = CameraSystem.TryGetPtr(in world.Cameras, camH);
            var vp = new SDL.GPUViewport { X = 0f, Y = 0f, W = 1280f, H = 720f, MinDepth = 0f, MaxDepth = 1f };
            var fullScissor = new SDL.Rect { X = 0, Y = 0, W = 1280, H = 720 };
            Mat4 uiVp = Mat4.CreateOrtho(0f, 1280f, 0f, 720f, -10f, 10f);
            Vec4 hugeOffscreen = new Vec4(1e12f, 1e12f, 1e12f, 1e12f);
            Assert.True(!BatchRenderer.TryComputeClipScissor(in uiVp, in vp, in fullScissor, in hugeOffscreen, out _),
                "Huge off-screen ClipRect culled safely without int overflow");
            Vec4 hugeSpanning = new Vec4(-1e12f, -1e12f, 2e12f, 2e12f);
            Assert.True(BatchRenderer.TryComputeClipScissor(in uiVp, in vp, in fullScissor, in hugeSpanning, out SDL.Rect clamped) &&
                        clamped.X == 0 && clamped.Y == 0 && clamped.W == 1280 && clamped.H == 720,
                "Huge screen-covering ClipRect clamps cleanly to full camera scissor");
            Mat4 negWMat = cam->ViewProjMatrix;
            negWMat.C3.W = -1f;
            negWMat.C0.W = 0f;
            negWMat.C1.W = 0f;
            Vec4 tinyRect = new Vec4(0f, 0f, 1f, 1f);
            Assert.True(!BatchRenderer.TryComputeClipScissor(in negWMat, in vp, in fullScissor, in tinyRect, out _),
                "Negative-W clip coordinates rejected cleanly");
        }
        finally
        {
            bundleArena.Dispose();
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after PBR batching & scissor tests");
    }

    private static void TestGpuPbrMapsAndPostFxEndToEnd()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(8 * 1024 * 1024, 2 * 1024 * 1024, 2 * 1024 * 1024, 256 * 1024);
        var bundleArena = LinearArena.Create(2 * 1024 * 1024);
        var world = EngineWorld.Create(ref alloc.Persistent, 128, 64);

        PlatformWindow platform = default;
        GpuContext* gpu = null;
        try
        {
            platform = PlatformSystem.InitWindow("BringPbrPostFxTest", 320, 180, hidden: true);
            gpu = alloc.Persistent.Alloc<GpuContext>(1, 64);
            GpuSystem.Init(gpu, platform.Window, ref alloc.Persistent, ref world.Assets);
            ShaderSystem.CompileBuiltinShaders(ref *gpu);

            Assert.True(gpu->BuiltinPostFxBloomExtractShader.IsValid, "BuiltinPostFxBloomExtractShader compiled");
            Assert.True(gpu->BuiltinPostFxBlurShader.IsValid, "BuiltinPostFxBlurShader compiled");
            Assert.True(gpu->BuiltinPostFxCompositeShader.IsValid, "BuiltinPostFxCompositeShader compiled");
            Assert.True(gpu->DefaultFlatNormalTexture != nint.Zero, "DefaultFlatNormalTexture created");
            Assert.True(gpu->DefaultBlackTexture != nint.Zero, "DefaultBlackTexture created");
            Assert.True(!ShaderSystem.ReleaseShader(ref *gpu, gpu->BuiltinPostFxCompositeShader), "Cannot release built-in Post-FX shader");

            BundleId bId = BundleId.Create(1, 1);
            var boxSpec = GlbBuilder.CreateBoxSpec(new Vec3(1.4f, 1.4f, 1.4f), ColorF.White);
            byte[] boxGlb = GlbBuilder.BuildGlb(in boxSpec, includeDemoAnimation: false);
            GltfHandle boxGltf = GltfLoader.LoadFromMemory(boxGlb, null, ref bundleArena, ref alloc.Scratch, ref world.Assets, ref world.Animations, bId, StringId.Hash("pbr_cube"));
            MeshHandle cube = AssetSystem.TryGetGltf(in world.Assets, boxGltf)->Primitives[0].Mesh;
            TextureHandle albedo = TextureLoader.CreateSolidColor(new Color32(230, 180, 120, 255), ref bundleArena, ref world.Assets, bId, StringId.Hash("albedo"));
            TextureHandle normal = TextureLoader.CreateSolidColor(new Color32(160, 140, 240, 255), ref bundleArena, ref world.Assets, bId, StringId.Hash("normal"));
            TextureHandle mr = TextureLoader.CreateSolidColor(new Color32(0, 64, 220, 255), ref bundleArena, ref world.Assets, bId, StringId.Hash("mr"));
            TextureHandle occBright = TextureLoader.CreateSolidColor(new Color32(255, 255, 255, 255), ref bundleArena, ref world.Assets, bId, StringId.Hash("occ_bright"));
            TextureHandle occDark = TextureLoader.CreateSolidColor(new Color32(10, 10, 10, 255), ref bundleArena, ref world.Assets, bId, StringId.Hash("occ_dark"));
            TextureHandle emis = TextureLoader.CreateSolidColor(new Color32(255, 220, 140, 255), ref bundleArena, ref world.Assets, bId, StringId.Hash("emis"));

            MaterialHandle matH = AssetSystem.RegisterMaterial(ref world.Assets, new MaterialAssetData
            {
                OwnerBundle = bId,
                Name = StringId.Hash("emissive_pbr"),
                BaseColorFactor = ColorF.White,
                BaseColorTexture = albedo,
                NormalTexture = normal,
                MetallicRoughnessTexture = mr,
                OcclusionTexture = occBright,
                EmissiveTexture = emis,
                NormalScale = 1.0f,
                OcclusionStrength = 1.0f,
                MetallicFactor = 0.8f,
                RoughnessFactor = 0.4f,
                EmissiveFactor = new Vec3(4.5f, 3.0f, 1.2f), // Strong HDR > 1.0 triggers unmistakable Bloom halo!
            });

            EntityId eCube = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, eCube, Vec3.Zero);
            int mrIdx = RenderComponentSystem.AddMeshRenderer(ref world.RenderComponents, eCube, cube, matH, default, ColorF.White, 1u, AnimPlayerHandle.Invalid);

            // HUD sprite on DepthOrder=100 camera (+Y up => y=150 maps to top-down pixel row 30)
            EntityId eUi = EntitySystem.Spawn(ref world.Entities);
            TransformSystem.Add(ref world.Transforms, eUi, new Vec3(40f, 150f, 0f));
            RenderComponentSystem.AddSprite(ref world.RenderComponents, new SpriteData
            {
                Entity = eUi,
                Size = new Vec2(32f, 20f),
                Pivot = new Vec2(0.5f, 0.5f),
                UvRect = new Vec4(0f, 0f, 1f, 1f),
                Color = new ColorF(0f, 1f, 0f, 1f),
                LayerMask = 1u << 31,
                Visible = 1,
                DepthTest = 0,
                BlendMode = SpriteBlendMode.AlphaBlend,
            });

            TransformSystem.PropagateHierarchy(ref world.Transforms);

            CameraHandle sceneCam = CameraSystem.CreatePerspective(ref world.Cameras, new Vec3(0f, 0f, 5.5f), Vec3.Zero);
            CameraData* sc = CameraSystem.TryGetPtr(in world.Cameras, sceneCam);
            sc->DepthOrder = 0;
            sc->LayerMask = 1u;
            sc->ClearColor = new ColorF(0.0f, 0.0f, 0.0f, 1f);

            CameraSystem.CreateOrthographicUI(ref world.Cameras, 320f, 180f, depthOrder: 100, layerMask: 1u << 31);
            CameraSystem.UpdateAll(ref world.Cameras, in world.Transforms, 1f / 60f, 320, 180);
            GpuSystem.EnsureCaptureTarget(ref *gpu, 320, 180);

            // 1. Render with Bloom OFF vs Bloom ON -> verify cube center is bright AND Bloom visibly lights surrounding dark halo!
            PostFxSettings pfxNoBloom = PostFxSettings.Default;
            pfxNoBloom.BloomEnabled = 0;
            alloc.BeginFrame();
            BatchRenderer.RenderFrame(ref *gpu, ref world, ref alloc, SceneLighting.Default, in pfxNoBloom, captureToOffscreen: true);
            byte[] rgbaNoBloom = new byte[320 * 180 * 4];
            Assert.True(GpuSystem.ReadCaptureTextureRgba(ref *gpu, rgbaNoBloom), "Read HDR (Bloom OFF) capture succeeded");

            int centerIdx = (90 * 320 + 160) * 4;
            Assert.True(rgbaNoBloom[centerIdx + 0] > 180, $"3D PBR emissive cube center rendered brightly (R={rgbaNoBloom[centerIdx]})");

            PostFxSettings pfxBloom = PostFxSettings.Default;
            pfxBloom.BloomEnabled = 1;
            pfxBloom.BloomThreshold = 0.8f;
            pfxBloom.BloomIntensity = 1.2f;
            pfxBloom.BloomBlurPasses = 3;
            alloc.BeginFrame();
            BatchRenderer.RenderFrame(ref *gpu, ref world, ref alloc, SceneLighting.Default, in pfxBloom, captureToOffscreen: true);
            byte[] rgbaBloom = new byte[320 * 180 * 4];
            Assert.True(GpuSystem.ReadCaptureTextureRgba(ref *gpu, rgbaBloom), "Read HDR (Bloom ON) capture succeeded");
            Assert.True(gpu->LastFrameStats.SetPassCalls >= gpu->LastFrameStats.PipelineBinds, "SetPassCalls >= PipelineBinds including Bloom passes");

            // Measure dark halo band just outside the cube's silhouette (excluding HUD region x < 80)
            long haloSumNoBloom = SumDarkHaloLuminance(rgbaNoBloom, 320, 180, rgbaNoBloom);
            long haloSumBloom = SumDarkHaloLuminance(rgbaBloom, 320, 180, rgbaNoBloom);
            Assert.True(haloSumBloom > haloSumNoBloom + 200L, $"Bloom visibly brightens dark halo around emissive cube (bloom={haloSumBloom} > off={haloSumNoBloom})");

            // 2. Exercise ToneMapMode.Reinhard and ToneMapMode.None
            pfxNoBloom.ToneMap = ToneMapMode.Reinhard;
            alloc.BeginFrame();
            BatchRenderer.RenderFrame(ref *gpu, ref world, ref alloc, SceneLighting.Default, in pfxNoBloom, captureToOffscreen: true);
            pfxNoBloom.ToneMap = ToneMapMode.None;
            alloc.BeginFrame();
            BatchRenderer.RenderFrame(ref *gpu, ref world, ref alloc, SceneLighting.Default, in pfxNoBloom, captureToOffscreen: true);

            // 2b. WS5-01: Radial vignette (strictly edge0 < edge1 smoothstep) produces finite pixels and darker corners than center
            ColorF prevClearColor = sc->ClearColor;
            sc->ClearColor = new ColorF(0.75f, 0.75f, 0.75f, 1f);
            PostFxSettings pfxVig = PostFxSettings.Default;
            pfxVig.BloomEnabled = 0;
            pfxVig.ToneMap = ToneMapMode.None;
            pfxVig.VignetteIntensity = 0.85f;
            pfxVig.VignetteSmoothness = 0.6f;
            alloc.BeginFrame();
            BatchRenderer.RenderFrame(ref *gpu, ref world, ref alloc, SceneLighting.Default, in pfxVig, captureToOffscreen: true);
            byte[] rgbaVig = new byte[320 * 180 * 4];
            Assert.True(GpuSystem.ReadCaptureTextureRgba(ref *gpu, rgbaVig), "Read vignette Post-FX capture succeeded");
            sc->ClearColor = prevClearColor;

            int vigMidBgIdx = (90 * 320 + 230) * 4;
            int vigCornerBrIdx = (178 * 320 + 318) * 4;
            int vigCornerBlIdx = (178 * 320 + 2) * 4;
            int vigCenterLuma = rgbaVig[centerIdx] + rgbaVig[centerIdx + 1] + rgbaVig[centerIdx + 2];
            int vigMidBgLuma = rgbaVig[vigMidBgIdx] + rgbaVig[vigMidBgIdx + 1] + rgbaVig[vigMidBgIdx + 2];
            int vigCornerBrLuma = rgbaVig[vigCornerBrIdx] + rgbaVig[vigCornerBrIdx + 1] + rgbaVig[vigCornerBrIdx + 2];
            int vigCornerBlLuma = rgbaVig[vigCornerBlIdx] + rgbaVig[vigCornerBlIdx + 1] + rgbaVig[vigCornerBlIdx + 2];
            Assert.True(vigCenterLuma > vigCornerBrLuma + 150 && vigCenterLuma > vigCornerBlLuma + 150,
                $"Vignette center brighter than corners (center={vigCenterLuma}, br={vigCornerBrLuma}, bl={vigCornerBlLuma})");
            Assert.True(vigMidBgLuma > vigCornerBrLuma + 150 && vigMidBgLuma > vigCornerBlLuma + 150,
                $"Vignette uniform mid-background brighter than corners (midBg={vigMidBgLuma}, br={vigCornerBrLuma}, bl={vigCornerBlLuma})");
            Assert.True(vigCornerBrLuma >= 15 && vigCornerBlLuma >= 15,
                $"Vignette corners darkened smoothly without NaN/black clamp (br={vigCornerBrLuma}, bl={vigCornerBlLuma})");

            // 3. Regression D7: Custom 1-Sampler Post-FX blue tint -> background turns blue while HUD sprite stays PURE GREEN (zero blue bleed!)
            string customPostFxHlsl = """
            struct PSInput
            {
                float4 ClipPos : SV_Position;
                float2 Uv      : TEXCOORD0;
            };

            PSInput VSMain(uint vertexId : SV_VertexID)
            {
                float2 uv = float2((vertexId << 1) & 2u, vertexId & 2u);
                PSInput o;
                o.Uv = uv;
                o.ClipPos = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
                return o;
            }

            SamplerState SceneSamp : register(s0, space2);
            Texture2D SceneTex : register(t0, space2);

            cbuffer PostFxUniforms : register(b0, space3)
            {
                float4 ExposureGammaBloom;
                float4 ColorGradeVignette;
                float4 ScreenTime;
                float4 CustomParams0;
                float4 CustomParams1;
            };

            float4 PSMain(PSInput input) : SV_Target0
            {
                float4 s = SceneTex.Sample(SceneSamp, input.Uv);
                return float4(saturate(s.rgb * 0.25 + CustomParams0.rgb), 1.0);
            }
            """;

            ShaderHandle customPfx = ShaderSystem.CompileFromSource(
                ref *gpu, customPostFxHlsl, "test_custom_postfx",
                ShaderVertexLayout.FullscreenPostFx, SDL.GPUCullMode.None);
            Assert.True(customPfx.IsValid, "Custom FullscreenPostFx shader compiled");

            pfxBloom.CustomShader = customPfx;
            pfxBloom.CustomParams0 = new Vec4(0f, 0f, 0.8f, 0f);
            alloc.BeginFrame();
            BatchRenderer.RenderFrame(ref *gpu, ref world, ref alloc, SceneLighting.Default, in pfxBloom, captureToOffscreen: true);
            byte[] rgbaCustom = new byte[320 * 180 * 4];
            Assert.True(GpuSystem.ReadCaptureTextureRgba(ref *gpu, rgbaCustom), "Read Custom Post-FX capture succeeded");

            int bgIdx = (160 * 320 + 300) * 4;
            Assert.True(rgbaCustom[bgIdx + 2] > 180, $"Custom Post-FX shader tinted background blue (B={rgbaCustom[bgIdx + 2]})");
            int hudIdx = (30 * 320 + 40) * 4;
            Assert.True(rgbaCustom[hudIdx + 1] > 220 && rgbaCustom[hudIdx + 0] < 20 && rgbaCustom[hudIdx + 2] < 20,
                $"HUD sprite bypassed custom blue Post-FX with zero bleed (RGB={rgbaCustom[hudIdx]},{rgbaCustom[hudIdx + 1]},{rgbaCustom[hudIdx + 2]})");

            // 4. Regression D5: Invalid 3-sampler FullscreenPostFx shader is rejected cleanly at compile time (zero slot leak),
            //    and invalid/mismatched/stale CustomShader handles fall back gracefully to builtin composite without crash
            int aliveShaderSlotsBefore = 0;
            for (int si = 0; si < gpu->MaxShaders; si++)
            {
                if (gpu->Shaders[si].Alive != 0)
                {
                    aliveShaderSlotsBefore++;
                }
            }

            string invalid3SampPostFx = """
            struct PSInput { float4 ClipPos : SV_Position; float2 Uv : TEXCOORD0; };
            PSInput VSMain(uint id : SV_VertexID) { float2 uv = float2((id << 1) & 2u, id & 2u); PSInput o; o.Uv = uv; o.ClipPos = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0); return o; }
            SamplerState S0 : register(s0, space2); Texture2D T0 : register(t0, space2);
            SamplerState S1 : register(s1, space2); Texture2D T1 : register(t1, space2);
            SamplerState S2 : register(s2, space2); Texture2D T2 : register(t2, space2);
            float4 PSMain(PSInput input) : SV_Target0 { return T0.Sample(S0, input.Uv) * 0.998 + T1.Sample(S1, input.Uv) * 0.001 + T2.Sample(S2, input.Uv) * 0.001; }
            """;
            ShaderHandle bad3Pfx = ShaderHandle.Invalid;
            bool rejected3Samp = false;
            try
            {
                bad3Pfx = ShaderSystem.CompileFromSource(ref *gpu, invalid3SampPostFx, "bad_3samp_postfx", ShaderVertexLayout.FullscreenPostFx, SDL.GPUCullMode.None);
            }
            catch (InvalidOperationException ex)
            {
                rejected3Samp = ex.Message.Contains("FullscreenPostFx", StringComparison.Ordinal) &&
                                ex.Message.Contains("samplers=3", StringComparison.Ordinal);
            }

            Assert.True(rejected3Samp && !bad3Pfx.IsValid, "3-sampler FullscreenPostFx shader rejected cleanly at compile time");

            int aliveShaderSlotsAfter = 0;
            for (int si = 0; si < gpu->MaxShaders; si++)
            {
                if (gpu->Shaders[si].Alive != 0)
                {
                    aliveShaderSlotsAfter++;
                }
            }

            Assert.Equal(aliveShaderSlotsBefore, aliveShaderSlotsAfter, "Rejected 3-sampler Post-FX compile leaked zero GPU shader slots");

            byte[] rgbaFallback = new byte[320 * 180 * 4];
            pfxBloom.CustomShader = bad3Pfx;
            alloc.BeginFrame();
            BatchRenderer.RenderFrame(ref *gpu, ref world, ref alloc, SceneLighting.Default, in pfxBloom, captureToOffscreen: true);
            Assert.True(GpuSystem.ReadCaptureTextureRgba(ref *gpu, rgbaFallback), "Read invalid-CustomShader Post-FX fallback capture succeeded");
            Assert.True(rgbaFallback[centerIdx + 0] > 180 && rgbaFallback[bgIdx + 2] < 40,
                $"Invalid CustomShader fell back to builtin Post-FX composite (centerR={rgbaFallback[centerIdx + 0]}, bgB={rgbaFallback[bgIdx + 2]})");

            pfxBloom.CustomShader = gpu->BuiltinPbrShader;
            alloc.BeginFrame();
            BatchRenderer.RenderFrame(ref *gpu, ref world, ref alloc, SceneLighting.Default, in pfxBloom, captureToOffscreen: true);
            Assert.True(GpuSystem.ReadCaptureTextureRgba(ref *gpu, rgbaFallback), "Read layout-mismatched CustomShader Post-FX fallback capture succeeded");
            Assert.True(rgbaFallback[centerIdx + 0] > 180 && rgbaFallback[bgIdx + 2] < 40,
                $"Layout-mismatched CustomShader fell back to builtin Post-FX composite (centerR={rgbaFallback[centerIdx + 0]}, bgB={rgbaFallback[bgIdx + 2]})");

            Assert.True(ShaderSystem.ReleaseShader(ref *gpu, customPfx), "Released custom Post-FX shader");
            pfxBloom.CustomShader = customPfx;
            alloc.BeginFrame();
            BatchRenderer.RenderFrame(ref *gpu, ref world, ref alloc, SceneLighting.Default, in pfxBloom, captureToOffscreen: true);

            // 5. Regression D7 (AO map GPU verification): compare ambient-only non-emissive cube with bright vs dark OcclusionTexture
            SceneLighting ambientOnly = SceneLighting.Default;
            ambientOnly.SunIntensity = 0f;
            ambientOnly.ShadowsEnabled = 0;
            ambientOnly.AmbientSky = new ColorF(0.8f, 0.8f, 0.8f, 1f);
            ambientOnly.AmbientGround = new ColorF(0.8f, 0.8f, 0.8f, 1f);

            MaterialAssetData* mPtr = AssetSystem.TryGetMaterial(in world.Assets, matH);
            mPtr->EmissiveFactor = Vec3.Zero;
            mPtr->MetallicFactor = 0f;
            mPtr->OcclusionTexture = occBright;
            alloc.BeginFrame();
            BatchRenderer.RenderFrame(ref *gpu, ref world, ref alloc, in ambientOnly, PostFxSettings.Disabled, captureToOffscreen: true);
            byte[] rgbaAoBright = new byte[320 * 180 * 4];
            Assert.True(GpuSystem.ReadCaptureTextureRgba(ref *gpu, rgbaAoBright), "Read bright-AO capture");

            mPtr->OcclusionTexture = occDark;
            alloc.BeginFrame();
            BatchRenderer.RenderFrame(ref *gpu, ref world, ref alloc, in ambientOnly, PostFxSettings.Disabled, captureToOffscreen: true);
            byte[] rgbaAoDark = new byte[320 * 180 * 4];
            Assert.True(GpuSystem.ReadCaptureTextureRgba(ref *gpu, rgbaAoDark), "Read dark-AO capture");
            Assert.True(rgbaAoBright[centerIdx] > rgbaAoDark[centerIdx] + 40,
                $"OcclusionTexture measurably darkens ambient shading (brightR={rgbaAoBright[centerIdx]} > darkR={rgbaAoDark[centerIdx]})");

            // 6. Regression D5: Custom 3-sampler Mesh3D shader (Albedo + Shadow + Normal) binds exact 3 samplers cleanly
            string custom3Samp3D = """
            #pragma pack_matrix(column_major)
            struct Instance3D { float4x4 Model; float4 BaseColor; float4 EmissiveMeta; float4 Extra; float4 CustomParams; };
            StructuredBuffer<Instance3D> Instances : register(t0, space0);
            StructuredBuffer<float4x4> JointPalette : register(t1, space0);
            cbuffer FrameUniformsVS : register(b0, space1) { float4x4 ViewProj; float4 CameraPosTime; };
            cbuffer BatchUniformsVS : register(b1, space1) { uint BaseInstance; uint3 _Pad; };
            struct VSInput { float3 Position : TEXCOORD0; float3 Normal : TEXCOORD1; float2 Uv0 : TEXCOORD2; float4 Color : TEXCOORD3; uint JointIndices : TEXCOORD4; float4 JointWeights : TEXCOORD5; float2 TangentHint : TEXCOORD6; uint InstanceId : SV_InstanceID; };
            struct PSInput { float4 ClipPos : SV_Position; float2 Uv0 : TEXCOORD0; };
            PSInput VSMain(VSInput input) { Instance3D inst = Instances[BaseInstance + input.InstanceId]; PSInput o; o.ClipPos = mul(ViewProj, mul(inst.Model, float4(input.Position, 1.0))); o.Uv0 = input.Uv0; return o; }
            SamplerState S0 : register(s0, space2); Texture2D T0 : register(t0, space2);
            SamplerState S1 : register(s1, space2); Texture2D T1 : register(t1, space2);
            SamplerState S2 : register(s2, space2); Texture2D T2 : register(t2, space2);
            float4 PSMain(PSInput input) : SV_Target0 { return float4(T2.Sample(S2, input.Uv0).rgb * (0.499 + 0.5 * T0.Sample(S0, input.Uv0).r + 0.001 * T1.Sample(S1, input.Uv0).r), 1.0); }
            """;
            ShaderHandle sh3Samp = ShaderSystem.CompileFromSource(ref *gpu, custom3Samp3D, "custom_3samp_3d", ShaderVertexLayout.Mesh3D, SDL.GPUCullMode.Back);
            Assert.True(sh3Samp.IsValid && ShaderSystem.TryGetShader(in *gpu, sh3Samp)->FragmentSamplerCount == 3, "Custom 3-sampler 3D shader reflected 3 samplers");
            mPtr->CustomShader = sh3Samp;
            alloc.BeginFrame();
            BatchRenderer.RenderFrame(ref *gpu, ref world, ref alloc, in ambientOnly, PostFxSettings.Disabled, captureToOffscreen: true);
            byte[] rgba3Samp = new byte[320 * 180 * 4];
            Assert.True(GpuSystem.ReadCaptureTextureRgba(ref *gpu, rgba3Samp) && rgba3Samp[centerIdx + 2] > 180,
                $"Custom 3-sampler 3D shader sampled NormalTexture blue channel cleanly (B={rgba3Samp[centerIdx + 2]})");
            mPtr->CustomShader = ShaderHandle.Invalid;
            Assert.True(ShaderSystem.ReleaseShader(ref *gpu, sh3Samp), "Released custom 3-sampler 3D shader");

            // 7. Regression A1: Skipped/discarded packet with dynamic Unicode bake still resyncs GPU atlas on next UploadPendingAssets!
            FontHandle dynFont = SdfFontLoader.BakeSdfFromSystemOrFile(null, ref bundleArena, ref world.Assets, bId, StringId.Hash("sync_font"), 32f, 512, 4);
            BatchRenderer.UploadPendingAssets(ref *gpu, ref world);
            FontAssetData* fPtr = AssetSystem.TryGetFont(in world.Assets, dynFont);
            TextureAssetData* fAtlas = AssetSystem.TryGetTexture(in world.Assets, fPtr->AtlasTexture);
            uint verBefore = fPtr->AtlasVersion;
            // Trigger dynamic Unicode bake or simulate version bump + dirty band
            SdfFontLoader.TryGetOrBakeGlyph(ref *fPtr, ref world.Assets, 0x011F, out _); // 'ğ'
            if (fPtr->AtlasVersion == verBefore)
            {
                // Procedural fallback font has no TrueType; simulate version bump to test version-tracking resync contract
                fPtr->AtlasVersion++;
                fPtr->AtlasDirty = 1;
                fPtr->DirtyMinY = 0;
                fPtr->DirtyMaxY = 16;
            }

            alloc.BeginFrame();
            var builtinSh = GpuSystem.GetBuiltinShaders(in *gpu);
            BatchRenderer.ExtractRenderPacket(in builtinSh, in world, in ambientOnly, ref alloc.Frame, ref alloc.Scratch, out RenderPacket droppedPacket);
            Assert.True(droppedPacket.TextureUploads.Count == 1, "Dirty font band captured into RenderPacket");
            // Intentionally discard droppedPacket without SubmitRenderPacket -> UploadPendingAssets must detect AtlasVersion mismatch and resync!
            BatchRenderer.UploadPendingAssets(ref *gpu, ref world);
            Assert.Equal(fPtr->AtlasVersion, gpu->Textures[fAtlas->GpuSlot].UploadedAtlasVersion,
                "UploadPendingAssets resynced GPU atlas version after skipped/dropped RenderPacket");

            // 8. Regression A1 (EnginePipeline): FlushBeforeSceneTransition must ONLY flush the single pending readSlot packet (never stale WriteSlot)!
            uint newerVer = fPtr->AtlasVersion + 2u;
            uint staleVer = fPtr->AtlasVersion + 1u;
            int rowBytes = fAtlas->Width * Math.Max((int)fAtlas->Channels, 1);
            byte* rowNew = alloc.Frame.Alloc<byte>(rowBytes);
            byte* rowStale = alloc.Frame.Alloc<byte>(rowBytes);
            NativeList<TextureSubUploadCmd> uploadsNew = NativeList<TextureSubUploadCmd>.CreateInArena(ref alloc.Frame, 1);
            uploadsNew.Add(new TextureSubUploadCmd
            {
                TextureGpuSlot = fAtlas->GpuSlot,
                TextureGpuGen = fAtlas->GpuSlotGen,
                DestX = 0,
                DestY = 0,
                Width = fAtlas->Width,
                Height = 1,
                ByteCount = rowBytes,
                Pixels = rowNew,
                TargetAtlasVersion = newerVer,
            });
            NativeList<TextureSubUploadCmd> uploadsStale = NativeList<TextureSubUploadCmd>.CreateInArena(ref alloc.Frame, 1);
            uploadsStale.Add(new TextureSubUploadCmd
            {
                TextureGpuSlot = fAtlas->GpuSlot,
                TextureGpuGen = fAtlas->GpuSlotGen,
                DestX = 0,
                DestY = 0,
                Width = fAtlas->Width,
                Height = 1,
                ByteCount = rowBytes,
                Pixels = rowStale,
                TargetAtlasVersion = staleVer,
            });
            EnginePipelineState pipe = default;
            pipe.WriteSlot = 1; // readSlot == 0 (Packet0 = pending newerVer), Packet1 = stale already-submitted olderVer
            pipe.HasRenderablePacket = 1;
            pipe.Packet0.Valid = 1;
            pipe.Packet0.TextureUploads = uploadsNew;
            pipe.Packet1.Valid = 1;
            pipe.Packet1.TextureUploads = uploadsStale;
            EnginePipelineSystem.FlushBeforeSceneTransition(&pipe, ref *gpu);
            Assert.Equal(newerVer, gpu->Textures[fAtlas->GpuSlot].UploadedAtlasVersion,
                "FlushBeforeSceneTransition flushed only pending readSlot and did not roll back UploadedAtlasVersion from stale WriteSlot");
            Assert.True(pipe.Packet0.Valid == 0 && pipe.Packet1.Valid == 0 && pipe.HasRenderablePacket == 0,
                "FlushBeforeSceneTransition cleared both packet valid flags and HasRenderablePacket");
            _ = mrIdx;
        }
        finally
        {
            if (gpu != null)
            {
                GpuSystem.Dispose(ref *gpu, ref world.Assets);
            }

            PlatformSystem.Shutdown(ref platform);
            bundleArena.Dispose();
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after GPU PBR + Post-FX tests");
    }

    private static void AssertGlbEmbeddedBrtxSrgbFlags(byte[] glb, bool[] expectedSrgb)
    {
        const uint GlbMagic = 0x46546C67u;
        const uint ChunkJson = 0x4E4F534Au;
        const uint ChunkBin = 0x004E4942u;

        Assert.True(glb.Length >= 20 && BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(0, 4)) == GlbMagic, "Valid GLB magic");
        ReadOnlySpan<byte> jsonSpan = default;
        ReadOnlySpan<byte> binSpan = default;
        int off = 12;
        while (off + 8 <= glb.Length)
        {
            int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(off, 4));
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(off + 4, 4));
            off += 8;
            if (type == ChunkJson)
            {
                jsonSpan = glb.AsSpan(off, len);
            }
            else if (type == ChunkBin)
            {
                binSpan = glb.AsSpan(off, len);
            }

            off += len;
        }

        using var doc = JsonDocument.Parse(jsonSpan.ToArray());
        JsonElement views = doc.RootElement.GetProperty("bufferViews");
        JsonElement images = doc.RootElement.GetProperty("images");
        Assert.Equal(expectedSrgb.Length, images.GetArrayLength(), "GLB image count matches");

        int imgIdx = 0;
        foreach (JsonElement img in images.EnumerateArray())
        {
            int bvIdx = img.GetProperty("bufferView").GetInt32();
            JsonElement bv = views[bvIdx];
            int bvOff = bv.TryGetProperty("byteOffset", out var oEl) ? oEl.GetInt32() : 0;
            int bvLen = bv.GetProperty("byteLength").GetInt32();
            ReadOnlySpan<byte> blob = binSpan.Slice(bvOff, bvLen);
            BrtxHeader hdr = MemoryMarshal.Read<BrtxHeader>(blob);
            Assert.Equal(BrtxHeader.MagicValue, hdr.Magic, $"Embedded image {imgIdx} is BRTX");
            bool actualSrgb = (hdr.Flags & 1u) != 0u;
            Assert.Equal(expectedSrgb[imgIdx], actualSrgb, $"Embedded BRTX image {imgIdx} header Srgb flag == {expectedSrgb[imgIdx]}");
            imgIdx++;
        }
    }

    private static byte[] BuildConstantWav16WithZeroByteJunk(int frameCount, float sampleValue, int sampleRate)
    {
        int dataBytes = frameCount * 2;
        // 12 (RIFF+WAVE) + 8 (0-byte JUNK chunk!) + 24 (fmt) + 8 (data header) + dataBytes
        byte[] wav = new byte[12 + 8 + 24 + 8 + dataBytes];
        Span<byte> s = wav;
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(0, 4), 0x46464952u);  // "RIFF"
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(4, 4), (uint)(wav.Length - 8));
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(8, 4), 0x45564157u);  // "WAVE"
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(12, 4), 0x4B4E554Au); // "JUNK"
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(16, 4), 0u);          // 0-byte chunk!
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(20, 4), 0x20746D66u); // "fmt "
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(24, 4), 16u);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(28, 2), 1);           // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(30, 2), 1);           // mono
        BinaryPrimitives.WriteInt32LittleEndian(s.Slice(32, 4), sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(36, 4), (uint)(sampleRate * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(40, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(42, 2), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(44, 4), 0x61746164u); // "data"
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(48, 4), (uint)dataBytes);
        short s16 = (short)(sampleValue * 32767f);
        for (int i = 0; i < frameCount; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(s.Slice(52 + i * 2, 2), s16);
        }

        return wav;
    }

    private static long SumDarkHaloLuminance(byte[] sampleRgba, int w, int h, byte[] referenceNoBloom)
    {
        long sum = 0;
        for (int y = 20; y < h - 20; y++)
        {
            for (int x = 90; x < w - 20; x++)
            {
                int o = (y * w + x) * 4;
                // Only inspect background pixels that were pure black when Bloom was OFF!
                if (referenceNoBloom[o] == 0 && referenceNoBloom[o + 1] == 0 && referenceNoBloom[o + 2] == 0)
                {
                    sum += sampleRgba[o] + sampleRgba[o + 1] + sampleRgba[o + 2];
                }
            }
        }

        return sum;
    }

    private static float ComputePeakAbs(float* buf, int count)
    {
        float peak = 0f;
        for (int i = 0; i < count; i++)
        {
            float a = DetMath.Abs(buf[i]);
            if (a > peak)
            {
                peak = a;
            }
        }

        return peak;
    }

    private static byte[] EncodeSolidPng4x4(byte r, byte g, byte b, byte a)
    {
        byte[] rgba = new byte[4 * 4 * 4];
        for (int i = 0; i < 16; i++)
        {
            rgba[i * 4 + 0] = r;
            rgba[i * 4 + 1] = g;
            rgba[i * 4 + 2] = b;
            rgba[i * 4 + 3] = a;
        }

        using var ms = new MemoryStream();
        var writer = new ImageWriter();
        writer.WritePng(rgba, 4, 4, ColorComponents.RedGreenBlueAlpha, ms);
        return ms.ToArray();
    }
}
