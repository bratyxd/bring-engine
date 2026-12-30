using System;
using BringEngine;

namespace BringEngine.Tests;

public static class Program
{
    public static int Main(string[] args)
    {
        bool headlessOnly = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--headless-only")
            {
                headlessOnly = true;
            }
        }

        Console.WriteLine($"{EngineInfo.Name} v{EngineInfo.Version} - CoreCLR Test Suite{(headlessOnly ? " (Headless Only)" : "")}");
        CoreTests.RunAll();
        LoggingTests.RunAll();
        SaveSystemTests.RunAll();
        AudioTests.RunAll();
        JobSystemTests.RunAll();
        NetworkingTests.RunAll();
        DeterministicNetTests.RunAll();
        SimulationTests.RunAll();
        TouchAndDisplayTests.RunAll(headlessOnly);
        TuioSystemTests.RunAll();
        CollisionTests.RunAll();
        TweenAnimParticleTests.RunAll();
        ParticleV2Tests.RunAll(headlessOnly);
        AssetBundleSceneGltfTests.RunAll();
        AssetPackingAndNineSliceTests.RunAll(headlessOnly);
        NineSliceUiScalingTests.RunAll(headlessOnly);
        Rig2DTests.RunAll(headlessOnly);
        BringRig2DTests.RunAll();
        UnicodeRichTextTests.RunAll(headlessOnly);
        TextAutoResizeAndCjkTests.RunAll();
        UiSystemTests.RunAll(headlessOnly);
        UiCanvasScalerTests.RunAll();
        UiShaderPipelineTests.RunAll(headlessOnly);
        UiLayoutShaderTests.RunAll();
        HtmlUiImportTests.RunAll();
        SafeHandlesAndContentTests.RunAll();
        LocalizationTests.RunAll();
        AudioStreamingPbrPostFxTests.RunAll(headlessOnly);
        AuthoringDataTests.RunAll(headlessOnly);
        EditorNumericInputTests.RunAll();
        EditorSchemaAndPluginTests.RunAll();
        RenderTests.RunAll(headlessOnly);
        CaptureAndReplayTests.RunAll(headlessOnly);
        ProfilingAndPacingTests.RunAll(headlessOnly);

        Console.WriteLine($"\nSummary: {Assert.Passed} passed, {Assert.Failed} failed.");
        return Assert.Failed == 0 ? 0 : 1;
    }
}
