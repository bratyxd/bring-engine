using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using BringEngine.Core.Handles;
using BringEngine.Core.Logging;
using BringEngine.Core.Memory;
using BringEngine.Networking;
using BringEngine.Simulation.Input;

namespace BringEngine.Tests;

public static class TuioSystemTests
{
    public static unsafe void RunAll()
    {
        Console.WriteLine("=== Networking: TUIO 1.1 / OSC 1.0 UDP Input Bridge (TuioSystem) ===");
        Assert.Run("Tuio_OscBundle_2Dcur_AddUpdateRetainRemoveAndNestedBundles", &TestOscBundle2DcurLifecycle);
        Assert.Run("Tuio_OscBundle_2Dobj_TangibleObjectsAndDualProfileFseq", &TestOscBundle2DobjAndDualProfile);
        Assert.Run("Tuio_FseqOrdering_DropStale_ImmediateMinusOne_AndSigned32Wraparound", &TestFseqOrderingWraparoundAndMinusOne);
        Assert.Run("Tuio_MalformedPackets_TruncatedInvalidTypesAndDeepNestingRejected", &TestMalformedAndDeeplyNestedPackets);
        Assert.Run("Tuio_Calibration_FlipSwapRoiCropDegenerateAndNanInfSanitization", &TestCalibrationAndNanInfSanitization);
        Assert.Run("Tuio_UdpLoopback_MultiReceiverStopRestartHandlesAndZeroLeak", &TestUdpLoopbackMultiReceiverLifecycleAndZeroLeak);
        Assert.Run("Tuio_ZeroGcHotPath_ProcessPacketAndUdpPoll", &TestZeroGcHotPaths);
        Assert.Run("Tuio_InitOom_RollsBackLinearArenaAndZeroLeak", &TestInitOomArenaRollback);
        Assert.Run("Tuio_InputBridge_LifecycleBeganMovedStationaryEndedAndScaling", &TestInputBridgeLifecycleAndScaling);
        Assert.Run("Tuio_InputBridge_SimultaneousMultiCursorWallAndCapacity", &TestInputBridgeSimultaneousMultiCursorWall);
        Assert.Run("Tuio_InputBridge_CoexistenceSdlSyntheticAndMultiReceiverUdp", &TestInputBridgeCoexistenceAndMultiReceiverUdp);
        Assert.Run("Tuio_InputBridge_ZeroGcHotPath", &TestInputBridgeZeroGcHotPath);
        Assert.Run("Tuio_ConcurrentLifecycle_PollStopAndDoubleShutdownZeroLeak", &TestConcurrentLifecyclePollStopAndDoubleShutdown);
        Assert.Run("Tuio_ReceiveErrorPolicy_InterruptedRetryAndFatalExit", &TestReceiveErrorContinueHelper);
        Assert.Run("Tuio_CleanShutdown_ZeroFirstChanceExceptionsWithHookEnabled", &TestCleanShutdownZeroExceptionsWithHookEnabled);
        Assert.Run("Tuio_InputBridge_FocusLostPreservesSameFrameCancelledEdge", &TestInputBridgeFocusLostPreservesCancelledEdge);
        Assert.Run("Tuio_Logging_ZeroGcTuioReceiverHandleFormatting", &TestLogZeroGcTuioReceiverHandleFormatting);
    }

    // =========================================================================
    // 1. /tuio/2Dcur OSC #bundle add/update/retain/remove + nested bundles
    // =========================================================================

    private static unsafe void TestOscBundle2DcurLifecycle()
    {
        TuioParserState parser = default;
        TuioConfig config = TuioConfig.Default;

        byte* pktBuf = stackalloc byte[2048];
        Span<byte> buf = new Span<byte>(pktBuf, 2048);
        TuioCursor* cursorsPtr = stackalloc TuioCursor[16];
        Span<TuioCursor> cursors = new Span<TuioCursor>(cursorsPtr, 16);

        // Frame 1: 3 simultaneous cursors with source + alive + set + fseq
        var writer = new TuioOscWriter(buf);
        writer.BeginBundle(1UL);
        writer.Write2DcurSourceElement("lidar@127.0.0.1"u8);
        ReadOnlySpan<int> alive1 = stackalloc int[] { 101, 102, 103 };
        writer.Write2DcurAliveElement(alive1);
        writer.Write2DcurSetElement(101, 0.10f, 0.20f, 0.01f, -0.02f, 0.05f);
        writer.Write2DcurSetElement(102, 0.50f, 0.60f, 0.03f, 0.04f, 0.10f);
        writer.Write2DcurSetElement(103, 0.90f, 0.80f, -0.05f, 0.00f, 0.25f);
        writer.Write2DcurFseqElement(1);
        Assert.True(!writer.HasOverflow, "Frame 1 packet encoded");

        Assert.True(TuioSystem.ProcessPacket(ref parser, writer.WrittenSpan(), in config), "Frame 1 committed");
        int count1 = TuioSystem.GetCursors(in parser, cursors);
        Assert.Equal(3, count1, "3 cursors active after frame 1");
        Assert.Equal(101, cursors[0].SessionId, "Cursor 0 id");
        Assert.Near(0.10f, cursors[0].X, 1e-5f, "Cursor 0 X");
        Assert.Near(0.20f, cursors[0].Y, 1e-5f, "Cursor 0 Y");
        Assert.Near(0.01f, cursors[0].VelocityX, 1e-5f, "Cursor 0 Vx");
        Assert.Near(-0.02f, cursors[0].VelocityY, 1e-5f, "Cursor 0 Vy");
        Assert.Near(0.05f, cursors[0].Acceleration, 1e-5f, "Cursor 0 Accel");

        Assert.Equal(102, cursors[1].SessionId, "Cursor 1 id");
        Assert.Near(0.50f, cursors[1].X, 1e-5f, "Cursor 1 X");
        Assert.Near(0.60f, cursors[1].Y, 1e-5f, "Cursor 1 Y");

        Assert.Equal(103, cursors[2].SessionId, "Cursor 2 id");
        Assert.Near(0.90f, cursors[2].X, 1e-5f, "Cursor 2 X");
        Assert.Near(0.80f, cursors[2].Y, 1e-5f, "Cursor 2 Y");

        TuioStats stats1 = TuioSystem.GetStats(in parser);
        Assert.Equal(1UL, stats1.PacketsReceived, "Stats PacketsReceived == 1");
        Assert.Equal(1UL, stats1.FramesCommitted, "Stats FramesCommitted == 1");
        Assert.Equal(3, stats1.ActiveCursorCount, "Stats ActiveCursorCount == 3");
        Assert.Equal(1, stats1.LastFseq, "Stats LastFseq == 1");
        Assert.Equal("lidar@127.0.0.1", stats1.Source.ToString(), "Stats Source");

        // Frame 2: nested #bundle + custom OSC message (i/f/s/b/d/h/t/T/F/N/I) + set BEFORE alive
        // Updates 102, retains stationary 101 (no set), deduplicates repeated 101 in alive, removes 103
        writer.Reset();
        writer.BeginBundle(2UL);

        int customElem = writer.BeginBundleElement();
        writer.BeginMessage("/custom/meta"u8, ",ifsbdhtTFNI"u8);
        writer.WriteInt32(77);
        writer.WriteFloat(1.5f);
        writer.WriteString("wall-A"u8);
        ReadOnlySpan<byte> blobData = stackalloc byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x42 };
        writer.WriteBlob(blobData);
        writer.WriteDouble(3.1415926535);
        writer.WriteInt64(9876543210123L);
        writer.WriteUInt64(0x0102030405060708UL);
        writer.EndBundleElement(customElem);

        int nestedBundleElem = writer.BeginBundleElement();
        writer.BeginBundle(3UL);
        writer.Write2DcurSetElement(102, 0.55f, 0.65f, 0.12f, -0.08f, 0.02f);
        ReadOnlySpan<int> alive2 = stackalloc int[] { 101, 102, 101 };
        writer.Write2DcurAliveElement(alive2);
        writer.Write2DcurFseqElement(2);
        writer.EndBundleElement(nestedBundleElem);
        Assert.True(!writer.HasOverflow, "Frame 2 nested bundle encoded");

        Assert.True(TuioSystem.ProcessPacket(ref parser, writer.WrittenSpan(), in config), "Frame 2 committed");
        int count2 = TuioSystem.GetCursors(in parser, cursors);
        Assert.Equal(2, count2, "2 cursors active after frame 2 (103 removed, duplicate 101 deduped)");
        Assert.Equal(101, cursors[0].SessionId, "Retained cursor 101");
        Assert.Near(0.10f, cursors[0].X, 1e-5f, "Stationary cursor 101 X preserved");
        Assert.Near(0.20f, cursors[0].Y, 1e-5f, "Stationary cursor 101 Y preserved");
        Assert.Equal(102, cursors[1].SessionId, "Updated cursor 102");
        Assert.Near(0.55f, cursors[1].X, 1e-5f, "Updated cursor 102 X");
        Assert.Near(0.65f, cursors[1].Y, 1e-5f, "Updated cursor 102 Y");

        // Frame 3: empty alive clears all cursors
        writer.Reset();
        writer.BeginBundle(4UL);
        writer.Write2DcurAliveElement(ReadOnlySpan<int>.Empty);
        writer.Write2DcurFseqElement(3);
        Assert.True(TuioSystem.ProcessPacket(ref parser, writer.WrittenSpan(), in config), "Frame 3 committed");
        Assert.Equal(0, TuioSystem.GetCursors(in parser, cursors), "All cursors cleared by empty alive");
        Assert.Equal(0, TuioSystem.GetStats(in parser).ActiveCursorCount, "Stats ActiveCursorCount == 0");

        // Frame 4: standalone non-bundle single OSC messages (alive -> set -> fseq)
        writer.Reset();
        writer.BeginMessage("/tuio/2Dcur"u8, ",si"u8);
        writer.WriteString("alive"u8);
        writer.WriteInt32(205);
        Assert.True(!TuioSystem.ProcessPacket(ref parser, writer.WrittenSpan(), in config), "Single alive msg stages without commit");

        writer.Reset();
        writer.BeginMessage("/tuio/2Dcur"u8, ",sifffff"u8);
        writer.WriteString("set"u8);
        writer.WriteInt32(205);
        writer.WriteFloat(0.33f);
        writer.WriteFloat(0.44f);
        writer.WriteFloat(0.0f);
        writer.WriteFloat(0.0f);
        writer.WriteFloat(0.0f);
        Assert.True(!TuioSystem.ProcessPacket(ref parser, writer.WrittenSpan(), in config), "Single set msg stages without commit");

        writer.Reset();
        writer.BeginMessage("/tuio/2Dcur"u8, ",si"u8);
        writer.WriteString("fseq"u8);
        writer.WriteInt32(4);
        Assert.True(TuioSystem.ProcessPacket(ref parser, writer.WrittenSpan(), in config), "Single fseq msg commits staged frame");

        int count4 = TuioSystem.GetCursors(in parser, cursors);
        Assert.Equal(1, count4, "1 cursor from single OSC messages");
        Assert.Equal(205, cursors[0].SessionId, "Single-msg cursor ID");
        Assert.Near(0.33f, cursors[0].X, 1e-5f, "Single-msg cursor X");
        Assert.Near(0.44f, cursors[0].Y, 1e-5f, "Single-msg cursor Y");
    }

    // =========================================================================
    // 2. /tuio/2Dobj tangible objects & coexistence with /tuio/2Dcur
    // =========================================================================

    private static unsafe void TestOscBundle2DobjAndDualProfile()
    {
        TuioParserState parser = default;
        TuioConfig config = TuioConfig.Default;

        byte* pktBuf = stackalloc byte[2048];
        Span<byte> buf = new Span<byte>(pktBuf, 2048);
        TuioCursor* cursorsPtr = stackalloc TuioCursor[8];
        TuioObject* objectsPtr = stackalloc TuioObject[8];
        Span<TuioCursor> cursors = new Span<TuioCursor>(cursorsPtr, 8);
        Span<TuioObject> objects = new Span<TuioObject>(objectsPtr, 8);

        // Single bundle containing BOTH /tuio/2Dcur (fseq=50) AND /tuio/2Dobj (fseq=50)
        var writer = new TuioOscWriter(buf);
        writer.BeginBundle(10UL);

        ReadOnlySpan<int> curAlive = stackalloc int[] { 7 };
        writer.Write2DcurAliveElement(curAlive);
        writer.Write2DcurSetElement(7, 0.25f, 0.75f, 0.0f, 0.0f, 0.0f);
        writer.Write2DcurFseqElement(50);

        writer.Write2DobjSourceElement("reactivision@127.0.0.1"u8);
        ReadOnlySpan<int> objAlive = stackalloc int[] { 501, 502 };
        writer.Write2DobjAliveElement(objAlive);
        writer.Write2DobjSetElement(501, 42, 0.30f, 0.40f, 1.25f, 0.05f, -0.03f, 0.15f, 0.01f, -0.02f);
        writer.Write2DobjSetElement(502, 99, 0.80f, 0.20f, 2.50f, -0.02f, 0.04f, -0.10f, 0.02f, 0.03f);
        writer.Write2DobjFseqElement(50);

        Assert.True(!writer.HasOverflow, "Dual profile bundle encoded");
        Assert.True(TuioSystem.ProcessPacket(ref parser, writer.WrittenSpan(), in config), "Dual profile bundle committed");

        Assert.Equal(1, TuioSystem.GetCursors(in parser, cursors), "2Dcur committed alongside 2Dobj");
        Assert.Equal(7, cursors[0].SessionId, "2Dcur session ID");

        int objCount = TuioSystem.GetObjects(in parser, objects);
        Assert.Equal(2, objCount, "2 tangible 2Dobj markers committed");
        Assert.Equal(501, objects[0].SessionId, "Obj 0 sessionId");
        Assert.Equal(42, objects[0].ClassId, "Obj 0 classId");
        Assert.Near(0.30f, objects[0].X, 1e-5f, "Obj 0 X");
        Assert.Near(0.40f, objects[0].Y, 1e-5f, "Obj 0 Y");
        Assert.Near(1.25f, objects[0].Angle, 1e-5f, "Obj 0 Angle");
        Assert.Near(0.05f, objects[0].VelocityX, 1e-5f, "Obj 0 Vx");
        Assert.Near(-0.03f, objects[0].VelocityY, 1e-5f, "Obj 0 Vy");
        Assert.Near(0.15f, objects[0].RotationVelocity, 1e-5f, "Obj 0 RotVel");
        Assert.Near(0.01f, objects[0].Acceleration, 1e-5f, "Obj 0 Accel");
        Assert.Near(-0.02f, objects[0].RotationAcceleration, 1e-5f, "Obj 0 RotAccel");

        Assert.Equal(502, objects[1].SessionId, "Obj 1 sessionId");
        Assert.Equal(99, objects[1].ClassId, "Obj 1 classId");

        TuioStats stats = TuioSystem.GetStats(in parser);
        Assert.Equal(0UL, stats.DroppedStaleFseq, "Independent per-profile fseq prevented false stale drop");
        Assert.Equal(2UL, stats.FramesCommitted, "Both 2Dcur and 2Dobj frames committed");
        Assert.Equal(50, stats.LastCursorFseq, "LastCursorFseq == 50");
        Assert.Equal(50, stats.LastObjectFseq, "LastObjectFseq == 50");
        Assert.Equal(1, stats.ActiveCursorCount, "ActiveCursorCount == 1");
        Assert.Equal(2, stats.ActiveObjectCount, "ActiveObjectCount == 2");
        Assert.Equal("reactivision@127.0.0.1", stats.Source.ToString(), "2Dobj source recorded");

        // Remove object 501, retain stationary 502
        writer.Reset();
        writer.BeginBundle(11UL);
        ReadOnlySpan<int> objAlive2 = stackalloc int[] { 502 };
        writer.Write2DobjAliveElement(objAlive2);
        writer.Write2DobjFseqElement(51);
        Assert.True(TuioSystem.ProcessPacket(ref parser, writer.WrittenSpan(), in config), "Obj frame 51 committed");
        Assert.Equal(1, TuioSystem.GetObjects(in parser, objects), "1 object remains");
        Assert.Equal(502, objects[0].SessionId, "Obj 502 retained");
        Assert.Equal(99, objects[0].ClassId, "Obj 502 classId preserved");
    }

    // =========================================================================
    // 3. fseq ordering, stale drop, fseq == -1 immediate apply, signed 32-bit wrap
    // =========================================================================

    private static unsafe void TestFseqOrderingWraparoundAndMinusOne()
    {
        TuioParserState parser = default;
        TuioConfig config = TuioConfig.Default;

        byte* pktBuf = stackalloc byte[512];
        Span<byte> buf = new Span<byte>(pktBuf, 512);
        TuioCursor* cursorsPtr = stackalloc TuioCursor[4];
        Span<TuioCursor> cursors = new Span<TuioCursor>(cursorsPtr, 4);

        // Frame 10 -> accepted
        WriteSingleCursorBundle(buf, 1, 0.25f, 0.50f, fseq: 10, out int len);
        Assert.True(TuioSystem.ProcessPacket(ref parser, buf.Slice(0, len), in config), "fseq 10 accepted");
        Assert.Equal(1, TuioSystem.GetCursors(in parser, cursors), "1 cursor after fseq 10");
        Assert.Near(0.25f, cursors[0].X, 1e-5f, "Cursor X after fseq 10");

        // Duplicate fseq 10 -> dropped
        WriteSingleCursorBundle(buf, 1, 0.99f, 0.99f, fseq: 10, out len);
        Assert.True(!TuioSystem.ProcessPacket(ref parser, buf.Slice(0, len), in config), "Duplicate fseq 10 dropped");
        Assert.Equal(1UL, TuioSystem.GetStats(in parser).DroppedStaleFseq, "DroppedStaleFseq == 1");
        Assert.Equal(1, TuioSystem.GetCursors(in parser, cursors), "Cursor still present");
        Assert.Near(0.25f, cursors[0].X, 1e-5f, "Committed cursor X unchanged after duplicate");

        // Older fseq 9 with empty alive -> dropped without clearing active cursor
        var writer = new TuioOscWriter(buf);
        writer.BeginBundle(2UL);
        writer.Write2DcurAliveElement(ReadOnlySpan<int>.Empty);
        writer.Write2DcurFseqElement(9);
        Assert.True(!TuioSystem.ProcessPacket(ref parser, writer.WrittenSpan(), in config), "Older fseq 9 dropped");
        Assert.Equal(2UL, TuioSystem.GetStats(in parser).DroppedStaleFseq, "DroppedStaleFseq == 2");
        Assert.Equal(1, TuioSystem.GetCursors(in parser, cursors), "Active cursor untouched by stale empty alive");
        Assert.Near(0.25f, cursors[0].X, 1e-5f, "Active cursor X still 0.25");

        // Immediate fseq == -1 -> ALWAYS applied, does not reset ordered sequence watermark (10)
        WriteSingleCursorBundle(buf, 1, 0.60f, 0.50f, fseq: -1, out len);
        Assert.True(TuioSystem.ProcessPacket(ref parser, buf.Slice(0, len), in config), "fseq == -1 accepted immediately");
        Assert.Equal(-1, TuioSystem.GetStats(in parser).LastFseq, "LastFseq == -1");
        Assert.Equal(1, TuioSystem.GetCursors(in parser, cursors), "Cursor active after -1");
        Assert.Near(0.60f, cursors[0].X, 1e-5f, "Cursor X updated by fseq == -1");

        // Out-of-order fseq 9 after -1 -> still dropped against watermark 10
        WriteSingleCursorBundle(buf, 1, 0.11f, 0.11f, fseq: 9, out len);
        Assert.True(!TuioSystem.ProcessPacket(ref parser, buf.Slice(0, len), in config), "fseq 9 still dropped after -1");
        Assert.Equal(3UL, TuioSystem.GetStats(in parser).DroppedStaleFseq, "DroppedStaleFseq == 3");
        Assert.Equal(1, TuioSystem.GetCursors(in parser, cursors), "Cursor still present");
        Assert.Near(0.60f, cursors[0].X, 1e-5f, "Cursor X still 0.60");

        // Next monotonic fseq 11 -> accepted
        WriteSingleCursorBundle(buf, 1, 0.70f, 0.50f, fseq: 11, out len);
        Assert.True(TuioSystem.ProcessPacket(ref parser, buf.Slice(0, len), in config), "fseq 11 accepted");
        Assert.Equal(11, TuioSystem.GetStats(in parser).LastFseq, "LastFseq == 11");

        // Signed 32-bit wraparound: int.MaxValue -> int.MinValue -> (reject delayed int.MaxValue) -> -2 -> 0
        WriteSingleCursorBundle(buf, 1, 0.80f, 0.50f, fseq: int.MaxValue, out len);
        Assert.True(TuioSystem.ProcessPacket(ref parser, buf.Slice(0, len), in config), "fseq int.MaxValue accepted");

        WriteSingleCursorBundle(buf, 1, 0.85f, 0.50f, fseq: int.MinValue, out len);
        Assert.True(TuioSystem.ProcessPacket(ref parser, buf.Slice(0, len), in config), "fseq int.MinValue accepted on signed wraparound");
        Assert.Equal(int.MinValue, TuioSystem.GetStats(in parser).LastFseq, "LastFseq == int.MinValue");

        WriteSingleCursorBundle(buf, 1, 0.12f, 0.50f, fseq: int.MaxValue, out len);
        Assert.True(!TuioSystem.ProcessPacket(ref parser, buf.Slice(0, len), in config), "Delayed pre-wrap int.MaxValue dropped");
        Assert.Equal(4UL, TuioSystem.GetStats(in parser).DroppedStaleFseq, "DroppedStaleFseq == 4");

        WriteSingleCursorBundle(buf, 1, 0.90f, 0.50f, fseq: -2, out len);
        Assert.True(TuioSystem.ProcessPacket(ref parser, buf.Slice(0, len), in config), "fseq -2 accepted");

        WriteSingleCursorBundle(buf, 1, 0.95f, 0.50f, fseq: 0, out len);
        Assert.True(TuioSystem.ProcessPacket(ref parser, buf.Slice(0, len), in config), "fseq 0 accepted after -2 (skipping -1)");
        Assert.Equal(1, TuioSystem.GetCursors(in parser, cursors), "Cursor present after wraparound");
        Assert.Near(0.95f, cursors[0].X, 1e-5f, "Final cursor X == 0.95");
    }

    // =========================================================================
    // 4. Malformed / truncated / deeply-nested OSC packets rejected cleanly
    // =========================================================================

    private static unsafe void TestMalformedAndDeeplyNestedPackets()
    {
        TuioParserState parser = default;
        TuioConfig config = TuioConfig.Default;

        byte* pktBuf = stackalloc byte[2048];
        Span<byte> buf = new Span<byte>(pktBuf, 2048);
        TuioCursor* cursorsPtr = stackalloc TuioCursor[4];
        Span<TuioCursor> cursors = new Span<TuioCursor>(cursorsPtr, 4);

        // Baseline valid frame
        WriteSingleCursorBundle(buf, 42, 0.40f, 0.60f, fseq: 1, out int validLen);
        Assert.True(TuioSystem.ProcessPacket(ref parser, buf.Slice(0, validLen), in config), "Baseline frame committed");

        ulong expectedMalformed = 0;

        // 1. Empty datagram
        Assert.True(!TuioSystem.ProcessPacket(ref parser, ReadOnlySpan<byte>.Empty, in config), "Empty rejected");
        expectedMalformed++;

        // 2. Non-4-byte-aligned datagram
        ReadOnlySpan<byte> unaligned = stackalloc byte[] { (byte)'/', (byte)'a', 0 };
        Assert.True(!TuioSystem.ProcessPacket(ref parser, unaligned, in config), "Unaligned rejected");
        expectedMalformed++;

        // 3. Garbage first byte
        ReadOnlySpan<byte> garbage = stackalloc byte[] { 0x01, 0x02, 0x03, 0x04 };
        Assert.True(!TuioSystem.ProcessPacket(ref parser, garbage, in config), "Garbage rejected");
        expectedMalformed++;

        // 4. Missing null terminator
        ReadOnlySpan<byte> noNull = stackalloc byte[] { (byte)'/', (byte)'a', (byte)'b', (byte)'c' };
        Assert.True(!TuioSystem.ProcessPacket(ref parser, noNull, in config), "Missing null terminator rejected");
        expectedMalformed++;

        // 5. Non-zero padding byte after string null terminator
        ReadOnlySpan<byte> badPad = stackalloc byte[]
        {
            (byte)'/', (byte)'a', 0, 0xFF,
            (byte)',', 0, 0, 0,
        };
        Assert.True(!TuioSystem.ProcessPacket(ref parser, badPad, in config), "Non-zero string padding rejected");
        expectedMalformed++;

        // 6. Missing typetag string
        ReadOnlySpan<byte> noTags = stackalloc byte[] { (byte)'/', (byte)'a', 0, 0 };
        Assert.True(!TuioSystem.ProcessPacket(ref parser, noTags, in config), "Missing typetags rejected");
        expectedMalformed++;

        // 7. Typetag missing leading comma
        ReadOnlySpan<byte> badTagPrefix = stackalloc byte[]
        {
            (byte)'/', (byte)'a', 0, 0,
            (byte)'i', 0, 0, 0,
        };
        Assert.True(!TuioSystem.ProcessPacket(ref parser, badTagPrefix, in config), "Typetag without comma rejected");
        expectedMalformed++;

        // 8. Unknown typetag 'z'
        ReadOnlySpan<byte> unknownTag = stackalloc byte[]
        {
            (byte)'/', (byte)'a', 0, 0,
            (byte)',', (byte)'z', 0, 0,
            0, 0, 0, 0,
        };
        Assert.True(!TuioSystem.ProcessPacket(ref parser, unknownTag, in config), "Unknown typetag rejected");
        expectedMalformed++;

        // 9. Truncated float argument
        ReadOnlySpan<byte> truncFloat = stackalloc byte[]
        {
            (byte)'/', (byte)'a', 0, 0,
            (byte)',', (byte)'f', 0, 0,
        };
        Assert.True(!TuioSystem.ProcessPacket(ref parser, truncFloat, in config), "Truncated float arg rejected");
        expectedMalformed++;

        // 10. Negative blob length
        ReadOnlySpan<byte> negBlob = stackalloc byte[]
        {
            (byte)'/', (byte)'a', 0, 0,
            (byte)',', (byte)'b', 0, 0,
            0xFF, 0xFF, 0xFF, 0xFC, // -4
        };
        Assert.True(!TuioSystem.ProcessPacket(ref parser, negBlob, in config), "Negative blob length rejected");
        expectedMalformed++;

        // 11. Overflowing huge blob length (0x7FFFFFFF)
        ReadOnlySpan<byte> hugeBlob = stackalloc byte[]
        {
            (byte)'/', (byte)'a', 0, 0,
            (byte)',', (byte)'b', 0, 0,
            0x7F, 0xFF, 0xFF, 0xFF,
        };
        Assert.True(!TuioSystem.ProcessPacket(ref parser, hugeBlob, in config), "Overflow blob length rejected");
        expectedMalformed++;

        // 12. Truncated #bundle header (12 bytes < 16)
        ReadOnlySpan<byte> shortBundle = stackalloc byte[]
        {
            (byte)'#', (byte)'b', (byte)'u', (byte)'n',
            (byte)'d', (byte)'l', (byte)'e', 0,
            0, 0, 0, 1,
        };
        Assert.True(!TuioSystem.ProcessPacket(ref parser, shortBundle, in config), "Truncated #bundle header rejected");
        expectedMalformed++;

        // 13. Bad #bundle magic
        ReadOnlySpan<byte> badMagic = stackalloc byte[]
        {
            (byte)'#', (byte)'b', (byte)'u', (byte)'n',
            (byte)'d', (byte)'l', (byte)'x', 0,
            0, 0, 0, 0, 0, 0, 0, 1,
        };
        Assert.True(!TuioSystem.ProcessPacket(ref parser, badMagic, in config), "Invalid #bundle magic rejected");
        expectedMalformed++;

        // 14. Bundle element with negative size & oversized length
        buf.Slice(0, 24).Clear();
        "#bundle\0"u8.CopyTo(buf);
        BinaryPrimitives.WriteInt32BigEndian(buf.Slice(16, 4), -8);
        Assert.True(!TuioSystem.ProcessPacket(ref parser, buf.Slice(0, 20), in config), "Negative element size rejected");
        expectedMalformed++;

        BinaryPrimitives.WriteInt32BigEndian(buf.Slice(16, 4), 100);
        Assert.True(!TuioSystem.ProcessPacket(ref parser, buf.Slice(0, 20), in config), "Oversized element size rejected");
        expectedMalformed++;

        // 15. Deeply nested #bundle (depth 12 > MaxBundleDepth = 8)
        int depth = TuioSystem.MaxBundleDepth + 4;
        int* elemStarts = stackalloc int[depth];
        var deepWriter = new TuioOscWriter(buf);
        deepWriter.BeginBundle(1UL);
        for (int d = 0; d < depth; d++)
        {
            elemStarts[d] = deepWriter.BeginBundleElement();
            deepWriter.BeginBundle((ulong)(d + 2));
        }

        deepWriter.Write2DcurFseqElement(99);
        for (int d = depth - 1; d >= 0; d--)
        {
            deepWriter.EndBundleElement(elemStarts[d]);
        }

        Assert.True(!deepWriter.HasOverflow, "Deeply nested bundle constructed");
        Assert.True(!TuioSystem.ProcessPacket(ref parser, deepWriter.WrittenSpan(), in config), "Excessively nested #bundle rejected safely");
        expectedMalformed++;

        // 16. Bundle containing a valid frame PLUS a semantically malformed TUIO message -> atomically rejected
        var atomicWriter = new TuioOscWriter(buf);
        atomicWriter.BeginBundle(5UL);
        atomicWriter.Write2DcurAliveElement(ReadOnlySpan<int>.Empty);
        atomicWriter.Write2DcurFseqElement(2);
        int badElem = atomicWriter.BeginBundleElement();
        atomicWriter.BeginMessage("/tuio/2Dcur"u8, ",sis"u8); // Invalid set arg types
        atomicWriter.WriteString("set"u8);
        atomicWriter.WriteInt32(99);
        atomicWriter.WriteString("not-a-float"u8);
        atomicWriter.EndBundleElement(badElem);
        Assert.True(!TuioSystem.ProcessPacket(ref parser, atomicWriter.WrittenSpan(), in config), "Bundle with malformed TUIO command rejected atomically");
        expectedMalformed++;

        TuioStats stats = TuioSystem.GetStats(in parser);
        Assert.Equal(expectedMalformed, stats.MalformedPackets, "All malformed packets counted accurately");
        Assert.Equal(1UL, stats.FramesCommitted, "No malformed packet committed a frame");
        Assert.Equal(1, TuioSystem.GetCursors(in parser, cursors), "Baseline cursor untouched after malformed storm");
        Assert.Equal(42, cursors[0].SessionId, "Baseline cursor ID intact");
        Assert.Near(0.40f, cursors[0].X, 1e-5f, "Baseline cursor X intact");
        Assert.Near(0.60f, cursors[0].Y, 1e-5f, "Baseline cursor Y intact");
    }

    // =========================================================================
    // 5. Coordinate calibration (FlipX/FlipY/SwapXY/ROI/Clamp) & NaN/Inf sanitize
    // =========================================================================

    private static unsafe void TestCalibrationAndNanInfSanitization()
    {
        byte* pktBuf = stackalloc byte[512];
        Span<byte> buf = new Span<byte>(pktBuf, 512);
        TuioCursor* cursorsPtr = stackalloc TuioCursor[4];
        TuioObject* objectsPtr = stackalloc TuioObject[4];
        Span<TuioCursor> cursors = new Span<TuioCursor>(cursorsPtr, 4);
        Span<TuioObject> objects = new Span<TuioObject>(objectsPtr, 4);

        // A. ROI crop + ClampToUnitRect = 1 vs 0
        TuioConfig roiClamped = new TuioConfig
        {
            MinX = 0.25f,
            MaxX = 0.75f,
            MinY = 0.20f,
            MaxY = 0.80f,
            ClampToUnitRect = 1,
        };
        TuioParserState parser = default;
        var writer = new TuioOscWriter(buf);
        writer.BeginBundle(1UL);
        ReadOnlySpan<int> ids = stackalloc int[] { 1, 2 };
        writer.Write2DcurAliveElement(ids);
        writer.Write2DcurSetElement(1, 0.50f, 0.50f, 0.10f, 0.30f, 0.5f);
        writer.Write2DcurSetElement(2, 0.10f, 0.95f, 0.0f, 0.0f, 0.0f); // Outside ROI
        writer.Write2DcurFseqElement(1);
        Assert.True(TuioSystem.ProcessPacket(ref parser, writer.WrittenSpan(), in roiClamped), "ROI clamped frame");
        Assert.Equal(2, TuioSystem.GetCursors(in parser, cursors), "2 cursors");
        Assert.Near(0.50f, cursors[0].X, 1e-4f, "ROI center X");
        Assert.Near(0.50f, cursors[0].Y, 1e-4f, "ROI center Y");
        Assert.Near(0.20f, cursors[0].VelocityX, 1e-4f, "ROI scaled Vx");
        Assert.Near(0.50f, cursors[0].VelocityY, 1e-4f, "ROI scaled Vy");
        Assert.Near(0.00f, cursors[1].X, 1e-4f, "Out-of-ROI X clamped to 0");
        Assert.Near(1.00f, cursors[1].Y, 1e-4f, "Out-of-ROI Y clamped to 1");

        TuioConfig roiUnclamped = roiClamped;
        roiUnclamped.ClampToUnitRect = 0;
        TuioSystem.ResetParser(ref parser);
        Assert.True(TuioSystem.ProcessPacket(ref parser, writer.WrittenSpan(), in roiUnclamped), "ROI unclamped frame");
        Assert.Equal(2, TuioSystem.GetCursors(in parser, cursors), "2 cursors unclamped");
        Assert.Near(-0.30f, cursors[1].X, 1e-4f, "Unclamped out-of-ROI X preserved");
        Assert.Near(1.25f, cursors[1].Y, 1e-4f, "Unclamped out-of-ROI Y preserved");

        // B. SwapXY + FlipX + FlipY on both cursor and object
        TuioConfig flipped = new TuioConfig
        {
            SwapXY = 1,
            FlipX = 1,
            FlipY = 1,
            ClampToUnitRect = 1,
        };
        TuioSystem.ResetParser(ref parser);
        writer.Reset();
        writer.BeginBundle(2UL);
        ReadOnlySpan<int> one = stackalloc int[] { 10 };
        writer.Write2DcurAliveElement(one);
        writer.Write2DcurSetElement(10, 0.20f, 0.70f, 0.10f, -0.30f, 0.2f);
        writer.Write2DcurFseqElement(1);
        writer.Write2DobjAliveElement(one);
        writer.Write2DobjSetElement(10, 5, 0.20f, 0.70f, 0.25f, 0.10f, -0.30f, 0.50f, 0.2f, 0.40f);
        writer.Write2DobjFseqElement(1);

        Assert.True(TuioSystem.ProcessPacket(ref parser, writer.WrittenSpan(), in flipped), "Swap+Flip frame");
        Assert.Equal(1, TuioSystem.GetCursors(in parser, cursors), "1 cursor");
        // Raw (0.2, 0.7) -> SwapXY (0.7, 0.2) -> FlipX/FlipY (0.3, 0.8)
        Assert.Near(0.30f, cursors[0].X, 1e-4f, "SwapXY+FlipX X");
        Assert.Near(0.80f, cursors[0].Y, 1e-4f, "SwapXY+FlipY Y");
        // Vel (0.1, -0.3) -> SwapXY (-0.3, 0.1) -> FlipX/FlipY (0.3, -0.1)
        Assert.Near(0.30f, cursors[0].VelocityX, 1e-4f, "SwapXY+FlipX Vx");
        Assert.Near(-0.10f, cursors[0].VelocityY, 1e-4f, "SwapXY+FlipY Vy");

        Assert.Equal(1, TuioSystem.GetObjects(in parser, objects), "1 object");
        // Angle: SwapXY -> pi/2 - 0.25, FlipX -> pi - (pi/2 - 0.25) = pi/2 + 0.25, FlipY -> -(pi/2 + 0.25)
        float expectedAngle = -((MathF.PI * 0.5f) + 0.25f);
        Assert.Near(expectedAngle, objects[0].Angle, 1e-4f, "SwapXY+FlipX+FlipY object angle");
        // 3 sign inversions (Swap, FlipX, FlipY) -> -rotVel
        Assert.Near(-0.50f, objects[0].RotationVelocity, 1e-4f, "SwapXY+FlipX+FlipY rotVel");

        // C. Degenerate ROI (Max <= Min, NaN/Inf) safely falls back to [0, 1]
        TuioConfig degenerateRoi = new TuioConfig
        {
            MinX = 0.8f,
            MaxX = 0.2f,
            MinY = float.NaN,
            MaxY = float.PositiveInfinity,
            ClampToUnitRect = 1,
        };
        TuioSystem.ResetParser(ref parser);
        WriteSingleCursorBundle(buf, 3, 0.42f, 0.73f, fseq: 1, out int degLen);
        Assert.True(TuioSystem.ProcessPacket(ref parser, buf.Slice(0, degLen), in degenerateRoi), "Degenerate ROI handled safely");
        Assert.Equal(1, TuioSystem.GetCursors(in parser, cursors), "1 cursor with degenerate ROI");
        Assert.Near(0.42f, cursors[0].X, 1e-5f, "Degenerate ROI X identity fallback");
        Assert.Near(0.73f, cursors[0].Y, 1e-5f, "Degenerate ROI Y identity fallback");

        // D. NaN / +Inf / -Inf sanitization
        TuioSystem.ResetParser(ref parser);
        writer.Reset();
        writer.BeginBundle(3UL);
        writer.Write2DcurAliveElement(one);
        writer.Write2DcurSetElement(10, float.NaN, float.PositiveInfinity, float.NegativeInfinity, float.NaN, float.PositiveInfinity);
        writer.Write2DcurFseqElement(1);
        writer.Write2DobjAliveElement(one);
        writer.Write2DobjSetElement(
            10,
            1,
            float.NegativeInfinity,
            float.NaN,
            float.PositiveInfinity,
            float.NaN,
            float.PositiveInfinity,
            float.NegativeInfinity,
            float.NaN,
            float.PositiveInfinity);
        writer.Write2DobjFseqElement(1);

        TuioConfig defaultCfg = TuioConfig.Default;
        Assert.True(TuioSystem.ProcessPacket(ref parser, writer.WrittenSpan(), in defaultCfg), "NaN/Inf packet accepted & sanitized");
        Assert.Equal(1, TuioSystem.GetCursors(in parser, cursors), "Sanitized cursor present");
        Assert.True(float.IsFinite(cursors[0].X) && cursors[0].X == 0f, "Cursor NaN X sanitized to 0");
        Assert.True(float.IsFinite(cursors[0].Y) && cursors[0].Y == 0f, "Cursor +Inf Y sanitized to 0");
        Assert.True(float.IsFinite(cursors[0].VelocityX) && cursors[0].VelocityX == 0f, "Cursor -Inf Vx sanitized to 0");
        Assert.True(float.IsFinite(cursors[0].VelocityY) && cursors[0].VelocityY == 0f, "Cursor NaN Vy sanitized to 0");
        Assert.True(float.IsFinite(cursors[0].Acceleration) && cursors[0].Acceleration == 0f, "Cursor +Inf Accel sanitized to 0");

        Assert.Equal(1, TuioSystem.GetObjects(in parser, objects), "Sanitized object present");
        Assert.True(float.IsFinite(objects[0].X) && objects[0].X == 0f, "Obj X sanitized");
        Assert.True(float.IsFinite(objects[0].Y) && objects[0].Y == 0f, "Obj Y sanitized");
        Assert.True(float.IsFinite(objects[0].Angle) && objects[0].Angle == 0f, "Obj Angle sanitized");
        Assert.True(float.IsFinite(objects[0].RotationVelocity) && objects[0].RotationVelocity == 0f, "Obj RotVel sanitized");
        Assert.True(float.IsFinite(objects[0].RotationAcceleration) && objects[0].RotationAcceleration == 0f, "Obj RotAccel sanitized");
    }

    // =========================================================================
    // 6. Real Loopback UDP Roundtrip, Multi-Receiver, Stop/Restart, Zero Leaks
    // =========================================================================

    private static unsafe void TestUdpLoopbackMultiReceiverLifecycleAndZeroLeak()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(1 * 1024 * 1024, 64 * 1024, 64 * 1024, 64 * 1024);
        string tempLogDir = Path.Combine(Path.GetTempPath(), $"bring_tuio_test_{Guid.NewGuid():N}");
        LogState* log = null;
        bool logStarted = false;

        TuioState tuio = default;
        Socket? sender = null;

        try
        {
            log = alloc.Persistent.Alloc<LogState>(1, 64);
            LogSystem.Start(log, ref alloc.Persistent, appName: "TuioTest", directoryOverride: tempLogDir, hookExceptions: false);
            logStarted = true;

            TuioSystem.Init(ref tuio, ref alloc.Persistent, log, maxReceivers: 3);

            TuioConfig loopbackCfg = TuioConfig.Loopback;
            TuioReceiverHandle h1 = TuioSystem.StartReceiver(ref tuio, port: 0, in loopbackCfg);
            TuioReceiverHandle h2 = TuioSystem.StartReceiver(ref tuio, port: 0, in loopbackCfg);
            Assert.True(h1.IsValid && h2.IsValid, "Both loopback receivers started");
            Assert.True(TuioSystem.IsActive(in tuio, h1) && TuioSystem.IsActive(in tuio, h2), "Both receivers active");

            ushort port1 = TuioSystem.GetBoundPort(in tuio, h1);
            ushort port2 = TuioSystem.GetBoundPort(in tuio, h2);
            Assert.True(port1 > 0 && port2 > 0 && port1 != port2, $"Distinct ephemeral ports bound ({port1}, {port2})");

            // Duplicate bind on already-bound port1 should fail cleanly without leaking native memory
            TuioReceiverHandle hDupPort = TuioSystem.StartReceiver(ref tuio, port: port1, in loopbackCfg);
            Assert.True(!hDupPort.IsValid, "Duplicate bind on already-bound port rejected cleanly");

            sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            byte[] sendBuf = new byte[1024];

            // Send /tuio/2Dcur bundle to receiver 1
            var w1 = new TuioOscWriter(sendBuf);
            w1.BeginBundle(100UL);
            w1.Write2DcurSourceElement("wall-floor@127.0.0.1"u8);
            ReadOnlySpan<int> curIds = stackalloc int[] { 11, 22 };
            w1.Write2DcurAliveElement(curIds);
            w1.Write2DcurSetElement(11, 0.25f, 0.50f, 0.1f, 0.2f, 0.05f);
            w1.Write2DcurSetElement(22, 0.75f, 0.80f, -0.1f, 0.0f, 0.01f);
            w1.Write2DcurFseqElement(7);
            sender.SendTo(sendBuf, 0, w1.BytesWritten, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, port1));

            // Send /tuio/2Dobj bundle to receiver 2
            var w2 = new TuioOscWriter(sendBuf);
            w2.BeginBundle(200UL);
            w2.Write2DobjSourceElement("table-pucks@127.0.0.1"u8);
            ReadOnlySpan<int> objIds = stackalloc int[] { 901 };
            w2.Write2DobjAliveElement(objIds);
            w2.Write2DobjSetElement(901, 15, 0.60f, 0.40f, 1.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f);
            w2.Write2DobjFseqElement(3);
            sender.SendTo(sendBuf, 0, w2.BytesWritten, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, port2));

            Assert.True(WaitForPoll(ref tuio, h1, timeoutMs: 5000), "Receiver 1 polled UDP 2Dcur frame");
            Assert.True(WaitForPoll(ref tuio, h2, timeoutMs: 5000), "Receiver 2 polled UDP 2Dobj frame");

            TuioCursor* cursorsPtr = stackalloc TuioCursor[8];
            Span<TuioCursor> cursors = new Span<TuioCursor>(cursorsPtr, 8);
            int curCount = TuioSystem.GetCursors(in tuio, h1, cursors);
            Assert.Equal(2, curCount, "Receiver 1 got 2 cursors");
            Assert.Equal(11, cursors[0].SessionId, "Receiver 1 cursor 0 id");
            Assert.Near(0.25f, cursors[0].X, 1e-4f, "Receiver 1 cursor 0 X");
            Assert.Equal(22, cursors[1].SessionId, "Receiver 1 cursor 1 id");
            Assert.Near(0.80f, cursors[1].Y, 1e-4f, "Receiver 1 cursor 1 Y");

            // Polling again with no new traffic returns false while preserving polled cursors
            Assert.True(!TuioSystem.Poll(ref tuio, h1), "Second poll with no new traffic returns false");
            Assert.Equal(2, TuioSystem.GetCursors(in tuio, h1, cursors), "Polled cursors persist across empty polls");

            TuioObject* objectsPtr = stackalloc TuioObject[8];
            Span<TuioObject> objects = new Span<TuioObject>(objectsPtr, 8);
            int objCount = TuioSystem.GetObjects(in tuio, h2, objects);
            Assert.Equal(1, objCount, "Receiver 2 got 1 object");
            Assert.Equal(901, objects[0].SessionId, "Receiver 2 object sessionId");
            Assert.Equal(15, objects[0].ClassId, "Receiver 2 object classId");

            TuioStats s1 = TuioSystem.GetStats(in tuio, h1);
            Assert.Equal(1UL, s1.PacketsReceived, "Receiver 1 PacketsReceived == 1");
            Assert.Equal(1UL, s1.FramesCommitted, "Receiver 1 FramesCommitted == 1");
            Assert.Equal(7, s1.LastFseq, "Receiver 1 LastFseq == 7");
            Assert.Equal("wall-floor@127.0.0.1", s1.Source.ToString(), "Receiver 1 Source");

            // Send malformed UDP datagram + stale fseq datagram to receiver 1 and verify live stats update
            byte[] badUdp = new byte[] { 0x01, 0x02, 0x03, 0x04 };
            sender.SendTo(badUdp, 0, badUdp.Length, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, port1));

            WriteSingleCursorBundle(sendBuf, 11, 0.99f, 0.99f, fseq: 5, out int staleLen);
            sender.SendTo(sendBuf, 0, staleLen, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, port1));

            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 5000)
            {
                TuioStats live = TuioSystem.GetStats(in tuio, h1);
                if (live.MalformedPackets >= 1 && live.DroppedStaleFseq >= 1)
                {
                    break;
                }

                Thread.Sleep(2);
            }

            TuioStats afterBad = TuioSystem.GetStats(in tuio, h1);
            Assert.True(afterBad.MalformedPackets >= 1, "Malformed UDP packet tracked in live stats");
            Assert.True(afterBad.DroppedStaleFseq >= 1, "Stale UDP fseq tracked in live stats");

            // Stop receiver 1, verify invalidation & idempotent double stop, then restart reusing slot
            TuioSystem.StopReceiver(ref tuio, h1);
            TuioSystem.StopReceiver(ref tuio, h1); // Idempotent
            Assert.True(!TuioSystem.IsActive(in tuio, h1), "Stopped handle inactive");
            Assert.Equal((ushort)0, TuioSystem.GetBoundPort(in tuio, h1), "Stopped handle port == 0");
            Assert.Equal(0, TuioSystem.GetCursors(in tuio, h1, cursors), "Stopped handle GetCursors == 0");

            TuioReceiverHandle h1Reused = TuioSystem.StartReceiver(ref tuio, port: 0, in loopbackCfg);
            Assert.True(h1Reused.IsValid, "Restarted receiver on freed slot");
            Assert.Equal(h1.Index, h1Reused.Index, "Freed slot reused");
            Assert.True(h1Reused.Generation != h1.Generation, "Generation incremented on slot reuse");

            // Stale h1 must NOT read or stop h1Reused
            Assert.True(!TuioSystem.IsActive(in tuio, h1), "Stale handle stays invalid after slot reuse");
            TuioSystem.StopReceiver(ref tuio, h1);
            Assert.True(TuioSystem.IsActive(in tuio, h1Reused), "Stale StopReceiver did not stop reused receiver");

            // Fill remaining slot (maxReceivers = 3), then verify pool exhaustion returns Invalid
            TuioReceiverHandle h3 = TuioSystem.StartReceiver(ref tuio, port: 0, in loopbackCfg);
            Assert.True(h3.IsValid, "3rd receiver started");
            TuioReceiverHandle h4Overflow = TuioSystem.StartReceiver(ref tuio, port: 0, in loopbackCfg);
            Assert.True(!h4Overflow.IsValid, "Pool exhaustion returns Invalid");

            // Verify Shutdown is idempotent
            TuioSystem.Shutdown(ref tuio);
            TuioSystem.Shutdown(ref tuio);
            Assert.True(!TuioSystem.IsActive(in tuio, h2), "All receivers inactive after Shutdown");
            Assert.True(!TuioSystem.IsActive(in tuio, h1Reused), "Reused receiver inactive after Shutdown");
        }
        finally
        {
            sender?.Dispose();
            TuioSystem.Shutdown(ref tuio);
            if (logStarted)
            {
                LogSystem.Stop(log);
            }

            alloc.Dispose();
            try
            {
                if (Directory.Exists(tempLogDir))
                {
                    Directory.Delete(tempLogDir, recursive: true);
                }
            }
            catch
            {
            }
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after UDP loopback lifecycle test");
        Assert.Equal(0L, NativeMemoryTracker.LiveBlocks, "Zero live native blocks after UDP loopback lifecycle test");
    }

    // =========================================================================
    // 7. Zero-GC Hot-Path Verification (ProcessPacket + UDP Poll/GetCursors)
    // =========================================================================

    private static unsafe void TestZeroGcHotPaths()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(512 * 1024, 64 * 1024, 64 * 1024, 64 * 1024);

        TuioState tuio = default;
        Socket? sender = null;

        try
        {
            // Part A: Zero-GC ProcessPacket + GetCursors + GetObjects + GetStats
            TuioParserState parser = default;
            TuioConfig config = TuioConfig.Default;
            byte* pktBuf = stackalloc byte[512];
            Span<byte> buf = new Span<byte>(pktBuf, 512);
            TuioCursor* cursorsPtr = stackalloc TuioCursor[8];
            TuioObject* objectsPtr = stackalloc TuioObject[8];
            Span<TuioCursor> cursors = new Span<TuioCursor>(cursorsPtr, 8);
            Span<TuioObject> objects = new Span<TuioObject>(objectsPtr, 8);

            // Warm up JIT
            WriteSingleCursorBundle(buf, 1, 0.2f, 0.3f, fseq: 1, out int warmLen);
            _ = TuioSystem.ProcessPacket(ref parser, buf.Slice(0, warmLen), in config);
            _ = TuioSystem.GetCursors(in parser, cursors);
            _ = TuioSystem.GetObjects(in parser, objects);
            _ = TuioSystem.GetStats(in parser);

            long gcBeforeParser = GC.GetAllocatedBytesForCurrentThread();
            int acc = 0;
            for (int f = 2; f < 502; f++)
            {
                WriteSingleCursorBundle(buf, 1, 0.25f, 0.75f, fseq: f, out int len);
                if (TuioSystem.ProcessPacket(ref parser, buf.Slice(0, len), in config))
                {
                    acc += TuioSystem.GetCursors(in parser, cursors);
                    acc += TuioSystem.GetObjects(in parser, objects);
                    acc += TuioSystem.GetStats(in parser).LastFseq;
                }
            }

            long gcAfterParser = GC.GetAllocatedBytesForCurrentThread();
            Assert.True(acc > 0, "Parser hot loop processed frames");
            Assert.Equal(0L, gcAfterParser - gcBeforeParser, "ProcessPacket + GetCursors/GetObjects/GetStats allocates 0 GC bytes");

            // Part B: Zero-GC UDP Poll + GetCursors + GetObjects + GetStats + IsActive + GetBoundPort
            TuioSystem.Init(ref tuio, ref alloc.Persistent, log: null, maxReceivers: 2);
            TuioConfig loopbackCfg = TuioConfig.Loopback;
            TuioReceiverHandle h = TuioSystem.StartReceiver(ref tuio, port: 0, in loopbackCfg);
            Assert.True(h.IsValid, "Zero-GC UDP receiver started");
            ushort port = TuioSystem.GetBoundPort(in tuio, h);

            sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            var endpoint = new IPEndPoint(IPAddress.Loopback, port);
            byte[] udpBuf = new byte[512];

            // Warm up UDP receiver + Poll path
            WriteSingleCursorBundle(udpBuf, 9, 0.5f, 0.5f, fseq: 1, out int udpLen);
            sender.SendTo(udpBuf, 0, udpLen, SocketFlags.None, endpoint);
            Assert.True(WaitForPoll(ref tuio, h, timeoutMs: 5000), "UDP warmup frame polled");
            _ = TuioSystem.GetCursors(in tuio, h, cursors);
            _ = TuioSystem.GetObjects(in tuio, h, objects);
            _ = TuioSystem.GetStats(in tuio, h);
            _ = TuioSystem.IsActive(in tuio, h);
            _ = TuioSystem.GetBoundPort(in tuio, h);

            // Send bursts and verify PublishSnapshot happens-before LiveFramesCommitted (R3):
            // as soon as GetStats().FramesCommitted reaches expectedTotal, Poll() MUST immediately yield that frame with 0 GC.
            int nextFseq = 2;
            for (int burst = 0; burst < 3; burst++)
            {
                int burstEnd = nextFseq + 4;
                for (int f = nextFseq; f <= burstEnd; f++)
                {
                    WriteSingleCursorBundle(udpBuf, 9, 0.05f * f, 0.5f, fseq: f, out udpLen);
                    sender.SendTo(udpBuf, 0, udpLen, SocketFlags.None, endpoint);
                }

                ulong expectedFrames = (ulong)burstEnd;
                Stopwatch sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 5000 && TuioSystem.GetStats(in tuio, h).FramesCommitted < expectedFrames)
                {
                    Thread.Sleep(1);
                }

                Assert.True(TuioSystem.GetStats(in tuio, h).FramesCommitted >= expectedFrames, $"UDP burst {burst} received by background thread");

                // Measure Logic-Thread Poll (with queued frames) + empty Poll + GetCursors + GetObjects + GetStats
                long gcBeforePoll = GC.GetAllocatedBytesForCurrentThread();
                bool gotFrame = TuioSystem.Poll(ref tuio, h);
                bool gotEmpty = TuioSystem.Poll(ref tuio, h);
                int polledCursors = TuioSystem.GetCursors(in tuio, h, cursors);
                int polledObjects = TuioSystem.GetObjects(in tuio, h, objects);
                TuioStats polledStats = TuioSystem.GetStats(in tuio, h);
                bool activeCheck = TuioSystem.IsActive(in tuio, h);
                ushort portCheck = TuioSystem.GetBoundPort(in tuio, h);
                long gcAfterPoll = GC.GetAllocatedBytesForCurrentThread();

                Assert.True(gotFrame && !gotEmpty && activeCheck && portCheck == port, $"UDP Poll state valid (burst {burst})");
                Assert.Equal(1, polledCursors, $"Polled cursor count == 1 (burst {burst})");
                Assert.Equal(0, polledObjects, $"Polled object count == 0 (burst {burst})");
                Assert.Equal(burstEnd, polledStats.LastFseq, $"Latest burst {burst} fseq == {burstEnd}");
                Assert.Equal(0L, gcAfterPoll - gcBeforePoll, $"TuioSystem UDP Poll + GetCursors/Objects/Stats allocates 0 GC bytes (burst {burst})");

                nextFseq = burstEnd + 1;
            }
        }
        finally
        {
            sender?.Dispose();
            TuioSystem.Shutdown(ref tuio);
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after zero-GC test");
        Assert.Equal(0L, NativeMemoryTracker.LiveBlocks, "Zero live native blocks after zero-GC test");
    }

    // =========================================================================
    // 8. Init OOM Rollback & Zero Leak
    // =========================================================================

    private static unsafe void TestInitOomArenaRollback()
    {
        NativeMemoryTracker.ResetStatsForTest();
        LinearArena tinyArena = LinearArena.Create(64);
        TuioState tuio = default;

        try
        {
            bool threwOom = false;
            try
            {
                TuioSystem.Init(ref tuio, ref tinyArena, log: null, maxReceivers: 8);
            }
            catch (OutOfMemoryException)
            {
                threwOom = true;
            }

            Assert.True(threwOom, "Init on undersized LinearArena throws OutOfMemoryException");
            Assert.Equal((nuint)0, tinyArena.Offset, "LinearArena rolled back cleanly on Init OOM");
            Assert.Equal((byte)0, tuio.Initialized, "TuioState remains uninitialized after OOM");
        }
        finally
        {
            TuioSystem.Shutdown(ref tuio);
            tinyArena.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after Init OOM rollback");
        Assert.Equal(0L, NativeMemoryTracker.LiveBlocks, "Zero live native blocks after Init OOM rollback");
    }

    // =========================================================================
    // 9. TUIO -> InputState Touch Bridge: Began -> Moved -> Stationary -> Ended
    // =========================================================================

    private static unsafe void TestInputBridgeLifecycleAndScaling()
    {
        InputState input = default;
        TuioCursor* cursorBuf = stackalloc TuioCursor[4];
        Span<TuioCursor> cursors = new Span<TuioCursor>(cursorBuf, 4);

        // Frame 1: Cursor 10 arrives at (0.25, 0.50) on 1920x1080 -> Began at (480, 540)
        input.BeginFrame();
        cursors[0] = new TuioCursor
        {
            SessionId = 10,
            X = 0.25f,
            Y = 0.50f,
        };

        int applied1 = TuioSystem.ApplyCursorsToInput(cursors.Slice(0, 1), ref input, 1920, 1080);
        Assert.Equal(1, applied1, "Frame 1 applied 1 cursor");
        Assert.Equal(1, input.TouchCount, "Frame 1 TouchCount == 1");
        Assert.Equal(1, input.ActiveTouchCount, "Frame 1 ActiveTouchCount == 1");
        Assert.True(input.TryGetTouch(TuioSystem.DefaultTouchDeviceId, 10L, out TouchPoint tp), "Default TUIO device ID resolves cursor 10");
        Assert.Equal((byte)TouchPhase.Began, (byte)tp.Phase, "Frame 1 phase == Began");
        Assert.Equal((byte)TouchSource.Tuio, (byte)tp.Source, "Frame 1 source == Tuio");
        Assert.Near(480f, tp.X, 1e-3f, "Frame 1 scaled X == 480");
        Assert.Near(540f, tp.Y, 1e-3f, "Frame 1 scaled Y == 540");
        Assert.Near(0f, tp.DeltaX, 1e-4f, "Frame 1 DeltaX == 0");
        Assert.Near(0f, tp.DeltaY, 1e-4f, "Frame 1 DeltaY == 0");
        Assert.Near(1f, tp.Pressure, 1e-4f, "Frame 1 pressure == 1");

        // Re-applying identical snapshot in same frame preserves Began
        int applied1Again = TuioSystem.ApplyCursorsToInput(cursors.Slice(0, 1), ref input, 1920, 1080);
        Assert.Equal(1, applied1Again, "Same-frame reapply returns 1");
        Assert.True(input.TryGetTouch(TuioSystem.DefaultTouchDeviceId, 10L, out tp), "Same-frame reapply cursor exists");
        Assert.Equal((byte)TouchPhase.Began, (byte)tp.Phase, "Same-frame reapply preserves Began");

        // Frame 2: Cursor 10 moves to (0.50, 0.75) -> Moved to (960, 810), Delta = (480, 270)
        input.BeginFrame();
        cursors[0].X = 0.50f;
        cursors[0].Y = 0.75f;
        int applied2 = TuioSystem.ApplyCursorsToInput(cursors.Slice(0, 1), ref input, 1920, 1080);
        Assert.Equal(1, applied2, "Frame 2 applied 1 cursor");
        Assert.True(input.TryGetTouch(TuioSystem.DefaultTouchDeviceId, 10L, out tp), "Frame 2 cursor 10 exists");
        Assert.Equal((byte)TouchPhase.Moved, (byte)tp.Phase, "Frame 2 phase == Moved");
        Assert.Near(960f, tp.X, 1e-3f, "Frame 2 X == 960");
        Assert.Near(810f, tp.Y, 1e-3f, "Frame 2 Y == 810");
        Assert.Near(480f, tp.PrevX, 1e-3f, "Frame 2 PrevX == 480");
        Assert.Near(540f, tp.PrevY, 1e-3f, "Frame 2 PrevY == 540");
        Assert.Near(480f, tp.DeltaX, 1e-3f, "Frame 2 DeltaX == 480");
        Assert.Near(270f, tp.DeltaY, 1e-3f, "Frame 2 DeltaY == 270");

        // Frame 3: Cursor 10 holds still at (0.50, 0.75) -> Stationary, Delta = (0, 0)
        input.BeginFrame();
        int applied3 = TuioSystem.ApplyCursorsToInput(cursors.Slice(0, 1), ref input, 1920, 1080);
        Assert.Equal(1, applied3, "Frame 3 stationary applied 1 cursor");
        Assert.True(input.TryGetTouch(TuioSystem.DefaultTouchDeviceId, 10L, out tp), "Frame 3 cursor 10 exists");
        Assert.Equal((byte)TouchPhase.Stationary, (byte)tp.Phase, "Frame 3 phase == Stationary when coords unchanged");
        Assert.Near(960f, tp.X, 1e-3f, "Frame 3 X preserved");
        Assert.Near(810f, tp.Y, 1e-3f, "Frame 3 Y preserved");
        Assert.Near(0f, tp.DeltaX, 1e-4f, "Frame 3 DeltaX == 0");
        Assert.Near(0f, tp.DeltaY, 1e-4f, "Frame 3 DeltaY == 0");

        // Frame 4: Cursor 10 lifts (empty cursor span) -> 1-frame Ended release edge
        input.BeginFrame();
        int applied4 = TuioSystem.ApplyCursorsToInput(ReadOnlySpan<TuioCursor>.Empty, ref input, 1920, 1080);
        Assert.Equal(0, applied4, "Frame 4 active applied count == 0");
        Assert.Equal(1, input.TouchCount, "Ended touch stays readable for 1 frame");
        Assert.Equal(0, input.ActiveTouchCount, "ActiveTouchCount == 0 when Ended");
        Assert.True(input.TryGetTouch(TuioSystem.DefaultTouchDeviceId, 10L, out tp), "Frame 4 Ended touch readable");
        Assert.Equal((byte)TouchPhase.Ended, (byte)tp.Phase, "Frame 4 phase == Ended");
        Assert.True(tp.IsEndedOrCancelled && !tp.IsDown, "Frame 4 Ended flags");
        Assert.Near(960f, tp.X, 1e-3f, "Frame 4 Ended X preserved");
        Assert.Near(810f, tp.Y, 1e-3f, "Frame 4 Ended Y preserved");
        Assert.Near(0f, tp.Pressure, 1e-4f, "Frame 4 Ended pressure == 0");

        // Frame 5: Next BeginFrame compacts Ended touch completely
        input.BeginFrame();
        int applied5 = TuioSystem.ApplyCursorsToInput(ReadOnlySpan<TuioCursor>.Empty, ref input, 1920, 1080);
        Assert.Equal(0, applied5, "Frame 5 applied count == 0");
        Assert.Equal(0, input.TouchCount, "Ended touch compacted on Frame 5 BeginFrame");
        Assert.True(!input.TryGetTouch(TuioSystem.DefaultTouchDeviceId, 10L, out _), "Cursor 10 removed after compaction");

        // Headless TuioParserState -> ApplyToInput + NaN/Inf/out-of-range clamping + non-positive dimensions
        TuioParserState parser = default;
        TuioConfig config = TuioConfig.Default;
        byte* pktBuf = stackalloc byte[512];
        Span<byte> pktSpan = new Span<byte>(pktBuf, 512);
        WriteSingleCursorBundle(pktSpan, 77, 0.5f, 0.25f, fseq: 1, out int pktLen);
        Assert.True(TuioSystem.ProcessPacket(ref parser, pktSpan.Slice(0, pktLen), in config), "Parser committed frame 1");

        input.BeginFrame();
        int parserApplied = TuioSystem.ApplyToInput(in parser, ref input, 3840, 2160, touchDeviceId: 500L);
        Assert.Equal(1, parserApplied, "ApplyToInput(TuioParserState) applied 1 cursor");
        Assert.True(input.TryGetTouch(500L, 77L, out tp), "Parser touch found under custom deviceId 500");
        Assert.Equal((byte)TouchPhase.Began, (byte)tp.Phase, "Parser touch Began");
        Assert.Near(1920f, tp.X, 1e-3f, "HiDPI scaled X == 1920");
        Assert.Near(540f, tp.Y, 1e-3f, "HiDPI scaled Y == 540");

        // Out-of-range / NaN / Inf coordinates clamped cleanly; non-positive pixel dims clamp to 0
        input.BeginFrame();
        cursors[0] = new TuioCursor
        {
            SessionId = 88,
            X = -0.5f,
            Y = 2.0f,
        };
        cursors[1] = new TuioCursor
        {
            SessionId = 89,
            X = float.NaN,
            Y = float.PositiveInfinity,
        };
        int clampedApplied = TuioSystem.ApplyCursorsToInput(cursors.Slice(0, 2), ref input, 1920, 1080, touchDeviceId: 600L);
        Assert.Equal(2, clampedApplied, "Clamped/sanitized cursors applied");
        Assert.True(input.TryGetTouch(600L, 88L, out TouchPoint c1), "Out-of-range cursor exists");
        Assert.Near(0f, c1.X, 1e-4f, "Negative X clamped to 0");
        Assert.Near(1080f, c1.Y, 1e-3f, "Y > 1 clamped to pixelHeight");
        Assert.True(input.TryGetTouch(600L, 89L, out TouchPoint c2), "NaN/Inf cursor exists");
        Assert.Equal(0f, c2.X, "NaN X sanitized to 0");
        Assert.Equal(0f, c2.Y, "+Inf Y sanitized to 0");

        input.BeginFrame();
        cursors[0] = new TuioCursor
        {
            SessionId = 90,
            X = 0.5f,
            Y = 0.5f,
        };
        TuioSystem.ApplyCursorsToInput(cursors.Slice(0, 1), ref input, 0, -1080, touchDeviceId: 700L);
        Assert.True(input.TryGetTouch(700L, 90L, out TouchPoint zeroDim), "Zero/negative pixel dim cursor exists");
        Assert.Equal(0f, zeroDim.X, "Zero pixelWidth produces X == 0");
        Assert.Equal(0f, zeroDim.Y, "Negative pixelHeight produces Y == 0");
    }

    // =========================================================================
    // 10. TUIO -> InputState: Simultaneous Multi-Cursor Wall & Capacity Guard
    // =========================================================================

    private static unsafe void TestInputBridgeSimultaneousMultiCursorWall()
    {
        const int WallContacts = 16;
        const long WallDeviceId = 0x5455_494F_0000_00A1L;

        InputState input = default;
        TuioCursor* cursorBuf = stackalloc TuioCursor[40];
        Span<TuioCursor> cursors = new Span<TuioCursor>(cursorBuf, 40);

        // Frame 1: 16 simultaneous wall contacts (kids/balls hitting an interactive wall)
        input.BeginFrame();
        for (int i = 0; i < WallContacts; i++)
        {
            cursors[i] = new TuioCursor
            {
                SessionId = 1000 + i,
                X = (i + 0.5f) / WallContacts,
                Y = 0.25f,
            };
        }

        int count1 = TuioSystem.ApplyCursorsToInput(cursors.Slice(0, WallContacts), ref input, 3840, 2160, WallDeviceId);
        Assert.Equal(WallContacts, count1, "16 simultaneous cursors applied");
        Assert.Equal(WallContacts, input.TouchCount, "16 touches in InputState");
        Assert.Equal(WallContacts, input.ActiveTouchCount, "16 active touches");

        for (int i = 0; i < WallContacts; i++)
        {
            Assert.True(input.TryGetTouch(WallDeviceId, 1000L + i, out TouchPoint tp), $"Wall cursor {i} present");
            Assert.Equal((byte)TouchPhase.Began, (byte)tp.Phase, $"Wall cursor {i} Began");
            Assert.Near(((i + 0.5f) / WallContacts) * 3840f, tp.X, 1e-2f, $"Wall cursor {i} X");
            Assert.Near(540f, tp.Y, 1e-2f, $"Wall cursor {i} Y");
        }

        // Frame 2:
        // - 0..5 move (+0.05 in Y -> +108 px)
        // - 6..11 stay stationary
        // - 12..15 leave (removed -> Ended)
        // - 16..19 new arrivals (Began)
        input.BeginFrame();
        int writeIdx = 0;
        for (int i = 0; i < 6; i++)
        {
            cursors[writeIdx++] = new TuioCursor
            {
                SessionId = 1000 + i,
                X = (i + 0.5f) / WallContacts,
                Y = 0.30f,
            };
        }

        for (int i = 6; i < 12; i++)
        {
            cursors[writeIdx++] = new TuioCursor
            {
                SessionId = 1000 + i,
                X = (i + 0.5f) / WallContacts,
                Y = 0.25f,
            };
        }

        for (int i = 16; i < 20; i++)
        {
            cursors[writeIdx++] = new TuioCursor
            {
                SessionId = 1000 + i,
                X = 0.75f,
                Y = 0.50f,
            };
        }

        int count2 = TuioSystem.ApplyCursorsToInput(cursors.Slice(0, writeIdx), ref input, 3840, 2160, WallDeviceId);
        Assert.Equal(16, count2, "Frame 2 has 16 active TUIO touches (6 moved + 6 stationary + 4 new)");
        Assert.Equal(20, input.TouchCount, "Frame 2 TouchCount == 20 (16 active + 4 Ended)");
        Assert.Equal(16, input.ActiveTouchCount, "Frame 2 ActiveTouchCount == 16");

        for (int i = 0; i < 6; i++)
        {
            Assert.True(input.TryGetTouch(WallDeviceId, 1000L + i, out TouchPoint tp), $"Moved cursor {i} exists");
            Assert.Equal((byte)TouchPhase.Moved, (byte)tp.Phase, $"Cursor {i} Moved");
            Assert.Near(108f, tp.DeltaY, 1e-2f, $"Cursor {i} DeltaY == 108");
        }

        for (int i = 6; i < 12; i++)
        {
            Assert.True(input.TryGetTouch(WallDeviceId, 1000L + i, out TouchPoint tp), $"Stationary cursor {i} exists");
            Assert.Equal((byte)TouchPhase.Stationary, (byte)tp.Phase, $"Cursor {i} Stationary");
            Assert.Near(0f, tp.DeltaX, 1e-4f, $"Cursor {i} DeltaX == 0");
            Assert.Near(0f, tp.DeltaY, 1e-4f, $"Cursor {i} DeltaY == 0");
        }

        for (int i = 12; i < 16; i++)
        {
            Assert.True(input.TryGetTouch(WallDeviceId, 1000L + i, out TouchPoint tp), $"Ended cursor {i} readable");
            Assert.Equal((byte)TouchPhase.Ended, (byte)tp.Phase, $"Cursor {i} Ended");
            Assert.Near(0f, tp.Pressure, 1e-4f, $"Ended cursor {i} pressure == 0");
        }

        for (int i = 16; i < 20; i++)
        {
            Assert.True(input.TryGetTouch(WallDeviceId, 1000L + i, out TouchPoint tp), $"New cursor {i} exists");
            Assert.Equal((byte)TouchPhase.Began, (byte)tp.Phase, $"New cursor {i} Began");
        }

        // Frame 3: Ended cursors compacted; verify 36-cursor overflow caps cleanly at MaxTouchPoints (32)
        input.BeginFrame();
        Assert.Equal(16, input.TouchCount, "Frame 3 compacted 4 Ended touches back to 16");
        for (int i = 0; i < 36; i++)
        {
            cursors[i] = new TuioCursor
            {
                SessionId = 2000 + i,
                X = 0.5f,
                Y = 0.5f,
            };
        }

        input.ClearTouches();
        int capped = TuioSystem.ApplyCursorsToInput(cursors.Slice(0, 36), ref input, 1920, 1080, WallDeviceId);
        Assert.Equal(InputState.MaxTouchPoints, capped, "36 cursors gracefully capped at MaxTouchPoints (32)");
        Assert.Equal(InputState.MaxTouchPoints, input.TouchCount, "TouchCount capped at 32");
    }

    // =========================================================================
    // 11. TUIO -> InputState: Coexistence (SDL + Synthetic + Multi-Receiver UDP)
    // =========================================================================

    private static unsafe void TestInputBridgeCoexistenceAndMultiReceiverUdp()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(512 * 1024, 64 * 1024, 64 * 1024, 64 * 1024);

        TuioState tuio = default;
        Socket? sender = null;

        try
        {
            TuioSystem.Init(ref tuio, ref alloc.Persistent, log: null, maxReceivers: 4);
            TuioConfig loopbackCfg = TuioConfig.Loopback;

            TuioReceiverHandle h1 = TuioSystem.StartReceiver(ref tuio, port: 0, in loopbackCfg);
            TuioReceiverHandle h2 = TuioSystem.StartReceiver(ref tuio, port: 0, in loopbackCfg);
            Assert.True(h1.IsValid && h2.IsValid, "Two loopback TUIO receivers started");

            long dev1 = TuioSystem.GetDefaultTouchDeviceId(h1);
            long dev2 = TuioSystem.GetDefaultTouchDeviceId(h2);
            Assert.True(dev1 != 0L && dev2 != 0L, "Derived receiver device IDs are non-zero");
            Assert.True(dev1 != dev2, "Two TUIO receivers derive distinct TouchDeviceIds");
            Assert.Equal(TuioSystem.DefaultTouchDeviceId | h1.Raw, dev1, "Receiver 1 derived device ID matches handle");
            Assert.Equal(TuioSystem.DefaultTouchDeviceId | h2.Raw, dev2, "Receiver 2 derived device ID matches handle");

            ushort port1 = TuioSystem.GetBoundPort(in tuio, h1);
            ushort port2 = TuioSystem.GetBoundPort(in tuio, h2);

            sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            byte[] sendBuf = new byte[1024];

            // Both TUIO receivers send overlapping SessionId = 101 at distinct coordinates
            WriteSingleCursorBundle(sendBuf, 101, 0.25f, 0.50f, fseq: 1, out int len1);
            sender.SendTo(sendBuf, 0, len1, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, port1));

            WriteSingleCursorBundle(sendBuf, 101, 0.75f, 0.25f, fseq: 1, out int len2);
            sender.SendTo(sendBuf, 0, len2, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, port2));

            Assert.True(WaitForPoll(ref tuio, h1, timeoutMs: 5000), "Receiver 1 polled frame 1");
            Assert.True(WaitForPoll(ref tuio, h2, timeoutMs: 5000), "Receiver 2 polled frame 1");

            // Frame 1: SDL touch (dev 1, finger 101) + Synthetic (dev 2, finger 101) + TUIO h1 (finger 101) + TUIO h2 (finger 101)
            InputState input = default;
            input.BeginFrame();
            Assert.True(input.UpsertTouch(1L, 101L, 100f, 200f, pressure: 0.8f, source: TouchSource.SdlTouch), "SDL touch inserted");
            Assert.True(input.UpsertTouch(2L, 101L, 300f, 400f, pressure: 0.6f, source: TouchSource.Synthetic), "Synthetic touch inserted");

            Assert.Equal(1, TuioSystem.ApplyToInput(in tuio, h1, ref input, 1920, 1080), "Receiver 1 applied 1 cursor");
            Assert.Equal(1, TuioSystem.ApplyToInput(in tuio, h2, ref input, 1920, 1080), "Receiver 2 applied 1 cursor");

            Assert.Equal(4, input.TouchCount, "All 4 overlapping-fingerId touches coexist cleanly");
            Assert.Equal(4, input.ActiveTouchCount, "All 4 touches active");

            Assert.True(input.TryGetTouch(1L, 101L, out TouchPoint sdlTp), "SDL touch intact");
            Assert.Equal((byte)TouchSource.SdlTouch, (byte)sdlTp.Source, "SDL source preserved");
            Assert.Near(100f, sdlTp.X, 1e-3f, "SDL X preserved");

            Assert.True(input.TryGetTouch(2L, 101L, out TouchPoint synTp), "Synthetic touch intact");
            Assert.Equal((byte)TouchSource.Synthetic, (byte)synTp.Source, "Synthetic source preserved");
            Assert.Near(300f, synTp.X, 1e-3f, "Synthetic X preserved");

            Assert.True(input.TryGetTouch(dev1, 101L, out TouchPoint t1), "Receiver 1 TUIO touch present");
            Assert.Equal((byte)TouchSource.Tuio, (byte)t1.Source, "Receiver 1 source == Tuio");
            Assert.Near(480f, t1.X, 1e-3f, "Receiver 1 X == 480");
            Assert.Near(540f, t1.Y, 1e-3f, "Receiver 1 Y == 540");

            Assert.True(input.TryGetTouch(dev2, 101L, out TouchPoint t2), "Receiver 2 TUIO touch present");
            Assert.Equal((byte)TouchSource.Tuio, (byte)t2.Source, "Receiver 2 source == Tuio");
            Assert.Near(1440f, t2.X, 1e-3f, "Receiver 2 X == 1440");
            Assert.Near(270f, t2.Y, 1e-3f, "Receiver 2 Y == 270");

            // Frame 2: Receiver 1 releases cursor 101 (empty alive), Receiver 2 holds still, SDL & Synthetic untouched
            var emptyWriter = new TuioOscWriter(sendBuf);
            emptyWriter.BeginBundle(2UL);
            emptyWriter.Write2DcurAliveElement(ReadOnlySpan<int>.Empty);
            emptyWriter.Write2DcurFseqElement(2);
            Assert.True(!emptyWriter.HasOverflow, "Empty alive bundle encoded");
            sender.SendTo(sendBuf, 0, emptyWriter.BytesWritten, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, port1));
            Assert.True(WaitForPoll(ref tuio, h1, timeoutMs: 5000), "Receiver 1 polled empty alive frame 2");

            input.BeginFrame();
            Assert.Equal(0, TuioSystem.ApplyToInput(in tuio, h1, ref input, 1920, 1080), "Receiver 1 now has 0 active cursors");
            Assert.Equal(1, TuioSystem.ApplyToInput(in tuio, h2, ref input, 1920, 1080), "Receiver 2 still has 1 active cursor");

            Assert.Equal(4, input.TouchCount, "Ended receiver 1 touch readable for 1 frame alongside 3 active");
            Assert.Equal(3, input.ActiveTouchCount, "3 active touches remain (SDL + Synthetic + Receiver 2)");

            Assert.True(input.TryGetTouch(dev1, 101L, out t1), "Receiver 1 touch readable as Ended");
            Assert.Equal((byte)TouchPhase.Ended, (byte)t1.Phase, "Receiver 1 touch transitioned to Ended");

            Assert.True(input.TryGetTouch(dev2, 101L, out t2), "Receiver 2 touch still active");
            Assert.Equal((byte)TouchPhase.Stationary, (byte)t2.Phase, "Receiver 2 touch stayed Stationary");

            Assert.True(input.TryGetTouch(1L, 101L, out sdlTp), "SDL touch untouched");
            Assert.Equal((byte)TouchPhase.Stationary, (byte)sdlTp.Phase, "SDL touch still Stationary");
            Assert.Equal((byte)TouchSource.SdlTouch, (byte)sdlTp.Source, "SDL touch source undisturbed");

            Assert.True(input.TryGetTouch(2L, 101L, out synTp), "Synthetic touch untouched");
            Assert.Equal((byte)TouchPhase.Stationary, (byte)synTp.Phase, "Synthetic touch still Stationary");
            Assert.Equal((byte)TouchSource.Synthetic, (byte)synTp.Source, "Synthetic touch source undisturbed");

            // Colliding explicit touchDeviceId with an existing SdlTouch must NEVER clobber SdlTouch
            TuioCursor* collideBuf = stackalloc TuioCursor[1];
            collideBuf[0] = new TuioCursor
            {
                SessionId = 101,
                X = 0.99f,
                Y = 0.99f,
            };
            TuioSystem.ApplyCursorsToInput(new ReadOnlySpan<TuioCursor>(collideBuf, 1), ref input, 1920, 1080, touchDeviceId: 1L);
            Assert.True(input.TryGetTouch(1L, 101L, out sdlTp), "SDL touch survived colliding touchDeviceId");
            Assert.Equal((byte)TouchSource.SdlTouch, (byte)sdlTp.Source, "SDL touch source not overwritten by TUIO");
            Assert.Near(100f, sdlTp.X, 1e-3f, "SDL touch X not overwritten by TUIO");

            // Invalid and stopped handles must return 0 without mutating InputState
            Assert.Equal(0, TuioSystem.ApplyToInput(in tuio, TuioReceiverHandle.Invalid, ref input, 1920, 1080), "Invalid handle returns 0");
            TuioSystem.StopReceiver(ref tuio, h2);
            Assert.Equal(0, TuioSystem.ApplyToInput(in tuio, h2, ref input, 1920, 1080), "Stopped handle returns 0");
            Assert.True(input.TryGetTouch(dev2, 101L, out t2), "Stopped handle does not mutate existing InputState");
            Assert.Equal((byte)TouchPhase.Stationary, (byte)t2.Phase, "Stopped handle left existing touch unchanged");

            // Two separate explicit touchDeviceIds via ApplyCursorsToInput remain completely isolated
            input.BeginFrame();
            TuioCursor* explicitBuf = stackalloc TuioCursor[2];
            explicitBuf[0] = new TuioCursor
            {
                SessionId = 5,
                X = 0.1f,
                Y = 0.2f,
            };
            explicitBuf[1] = new TuioCursor
            {
                SessionId = 5,
                X = 0.9f,
                Y = 0.8f,
            };
            Assert.Equal(1, TuioSystem.ApplyCursorsToInput(new ReadOnlySpan<TuioCursor>(explicitBuf, 1), ref input, 1000, 1000, touchDeviceId: 9001L), "Explicit device 9001 added");
            Assert.Equal(1, TuioSystem.ApplyCursorsToInput(new ReadOnlySpan<TuioCursor>(explicitBuf + 1, 1), ref input, 1000, 1000, touchDeviceId: 9002L), "Explicit device 9002 added");

            input.BeginFrame();
            Assert.Equal(0, TuioSystem.ApplyCursorsToInput(ReadOnlySpan<TuioCursor>.Empty, ref input, 1000, 1000, touchDeviceId: 9001L), "Explicit device 9001 ended");
            Assert.True(input.TryGetTouch(9001L, 5L, out TouchPoint d1Tp), "Explicit device 9001 touch Ended");
            Assert.Equal((byte)TouchPhase.Ended, (byte)d1Tp.Phase, "Device 9001 Ended");
            Assert.True(input.TryGetTouch(9002L, 5L, out TouchPoint d2Tp), "Explicit device 9002 unaffected");
            Assert.Equal((byte)TouchPhase.Stationary, (byte)d2Tp.Phase, "Device 9002 stayed Stationary");
            Assert.Near(900f, d2Tp.X, 1e-3f, "Device 9002 X preserved");
        }
        finally
        {
            sender?.Dispose();
            TuioSystem.Shutdown(ref tuio);
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after coexistence test");
        Assert.Equal(0L, NativeMemoryTracker.LiveBlocks, "Zero live native blocks after coexistence test");
    }

    // =========================================================================
    // 12. TUIO -> InputState: Zero-GC Verification on ApplyCursorsToInput & ApplyToInput
    // =========================================================================

    private static unsafe void TestInputBridgeZeroGcHotPath()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(512 * 1024, 64 * 1024, 64 * 1024, 64 * 1024);

        TuioState tuio = default;
        Socket? sender = null;

        try
        {
            TuioSystem.Init(ref tuio, ref alloc.Persistent, log: null, maxReceivers: 2);
            TuioConfig loopbackCfg = TuioConfig.Loopback;
            TuioReceiverHandle h = TuioSystem.StartReceiver(ref tuio, port: 0, in loopbackCfg);
            Assert.True(h.IsValid, "Zero-GC bridge receiver started");
            ushort port = TuioSystem.GetBoundPort(in tuio, h);

            sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            var ep = new IPEndPoint(IPAddress.Loopback, port);
            byte[] udpBuf = new byte[512];
            WriteSingleCursorBundle(udpBuf, 42, 0.4f, 0.6f, fseq: 1, out int udpLen);
            sender.SendTo(udpBuf, 0, udpLen, SocketFlags.None, ep);
            Assert.True(WaitForPoll(ref tuio, h, timeoutMs: 5000), "Zero-GC bridge initial UDP frame polled");

            InputState input = default;
            TuioParserState parser = default;
            TuioConfig cfg = TuioConfig.Default;
            byte* pktBuf = stackalloc byte[512];
            Span<byte> pktSpan = new Span<byte>(pktBuf, 512);
            TuioCursor* cursorBuf = stackalloc TuioCursor[8];
            Span<TuioCursor> cursors = new Span<TuioCursor>(cursorBuf, 8);

            // Warmup all paths so JIT compilation happens before GC measurement
            input.BeginFrame();
            WriteSingleCursorBundle(pktSpan, 7, 0.2f, 0.3f, fseq: 1, out int len);
            TuioSystem.ProcessPacket(ref parser, pktSpan.Slice(0, len), in cfg);
            cursors[0] = new TuioCursor
            {
                SessionId = 1,
                X = 0.1f,
                Y = 0.2f,
            };
            cursors[1] = new TuioCursor
            {
                SessionId = 2,
                X = 0.8f,
                Y = 0.9f,
            };
            _ = TuioSystem.ApplyCursorsToInput(cursors.Slice(0, 2), ref input, 1920, 1080, touchDeviceId: 4001L);
            _ = TuioSystem.ApplyToInput(in parser, ref input, 1920, 1080, touchDeviceId: 4002L);
            _ = TuioSystem.ApplyToInput(in tuio, h, ref input, 1920, 1080);
            input.BeginFrame();
            _ = TuioSystem.ApplyCursorsToInput(ReadOnlySpan<TuioCursor>.Empty, ref input, 1920, 1080, touchDeviceId: 4001L);

            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            int totalApplied = 0;
            for (int frame = 0; frame < 500; frame++)
            {
                input.BeginFrame();

                if ((frame & 3) == 3)
                {
                    totalApplied += TuioSystem.ApplyCursorsToInput(ReadOnlySpan<TuioCursor>.Empty, ref input, 1920, 1080, touchDeviceId: 4001L);
                }
                else
                {
                    float t = (frame & 15) / 15f;
                    cursors[0] = new TuioCursor
                    {
                        SessionId = 1,
                        X = t,
                        Y = 0.25f,
                    };
                    cursors[1] = new TuioCursor
                    {
                        SessionId = 2,
                        X = 0.50f,
                        Y = 0.75f,
                    };
                    totalApplied += TuioSystem.ApplyCursorsToInput(cursors.Slice(0, 2), ref input, 1920, 1080, touchDeviceId: 4001L);
                }

                WriteSingleCursorBundle(pktSpan, 7, (frame & 31) / 31f, 0.5f, fseq: frame + 2, out len);
                TuioSystem.ProcessPacket(ref parser, pktSpan.Slice(0, len), in cfg);
                totalApplied += TuioSystem.ApplyToInput(in parser, ref input, 1920, 1080, touchDeviceId: 4002L);

                _ = TuioSystem.Poll(ref tuio, h);
                totalApplied += TuioSystem.ApplyToInput(in tuio, h, ref input, 1920, 1080);
            }

            long gcAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.True(totalApplied > 0, "Zero-GC bridge loop applied touches");
            Assert.Equal(0L, gcAfter - gcBefore, "ApplyCursorsToInput & ApplyToInput allocate 0 GC bytes");
        }
        finally
        {
            sender?.Dispose();
            TuioSystem.Shutdown(ref tuio);
            alloc.Dispose();
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after zero-GC bridge test");
        Assert.Equal(0L, NativeMemoryTracker.LiveBlocks, "Zero live native blocks after zero-GC bridge test");
    }

    // =========================================================================
    // 13. Concurrent Lifecycle Stress (R1): Poll/GetStats + StopReceiver + Double Shutdown
    // =========================================================================

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct ConcurrentLifecycleCtx
    {
        public TuioState* State;
        public TuioReceiverHandle Handle1;
        public TuioReceiverHandle Handle2;
        public int GoFlag;
        public int StopReaders;
        public int ExceptionCount;
    }

    private static unsafe void ReaderWorkerEntry(object? arg)
    {
        if (arg is not nint raw || raw == nint.Zero)
        {
            return;
        }

        ConcurrentLifecycleCtx* ctx = (ConcurrentLifecycleCtx*)raw;
        TuioCursor* curBuf = stackalloc TuioCursor[8];
        TuioObject* objBuf = stackalloc TuioObject[8];
        Span<TuioCursor> cursors = new Span<TuioCursor>(curBuf, 8);
        Span<TuioObject> objects = new Span<TuioObject>(objBuf, 8);
        InputState localInput = default;

        while (Volatile.Read(ref ctx->GoFlag) == 0)
        {
            Thread.Yield();
        }

        try
        {
            while (Volatile.Read(ref ctx->StopReaders) == 0)
            {
                _ = TuioSystem.Poll(ref *ctx->State, ctx->Handle1);
                _ = TuioSystem.GetStats(in *ctx->State, ctx->Handle1);
                _ = TuioSystem.GetCursors(in *ctx->State, ctx->Handle1, cursors);
                _ = TuioSystem.GetObjects(in *ctx->State, ctx->Handle1, objects);
                _ = TuioSystem.IsActive(in *ctx->State, ctx->Handle1);
                _ = TuioSystem.GetBoundPort(in *ctx->State, ctx->Handle1);
                localInput.BeginFrame();
                _ = TuioSystem.ApplyToInput(in *ctx->State, ctx->Handle1, ref localInput, 1920, 1080);

                _ = TuioSystem.Poll(ref *ctx->State, ctx->Handle2);
                _ = TuioSystem.GetStats(in *ctx->State, ctx->Handle2);
            }
        }
        catch
        {
            Interlocked.Increment(ref ctx->ExceptionCount);
        }
    }

    private static unsafe void StopReceiverWorkerEntry(object? arg)
    {
        if (arg is not nint raw || raw == nint.Zero)
        {
            return;
        }

        ConcurrentLifecycleCtx* ctx = (ConcurrentLifecycleCtx*)raw;
        while (Volatile.Read(ref ctx->GoFlag) == 0)
        {
            Thread.Yield();
        }

        try
        {
            TuioSystem.StopReceiver(ref *ctx->State, ctx->Handle1);
        }
        catch
        {
            Interlocked.Increment(ref ctx->ExceptionCount);
        }
    }

    private static unsafe void StartReceiverWorkerEntry(object? arg)
    {
        if (arg is not nint raw || raw == nint.Zero)
        {
            return;
        }

        ConcurrentLifecycleCtx* ctx = (ConcurrentLifecycleCtx*)raw;
        while (Volatile.Read(ref ctx->GoFlag) == 0)
        {
            Thread.Yield();
        }

        try
        {
            TuioConfig cfg = TuioConfig.Loopback;
            _ = TuioSystem.StartReceiver(ref *ctx->State, port: 0, in cfg);
        }
        catch
        {
            Interlocked.Increment(ref ctx->ExceptionCount);
        }
    }

    private static unsafe void ShutdownWorkerEntry(object? arg)
    {
        if (arg is not nint raw || raw == nint.Zero)
        {
            return;
        }

        ConcurrentLifecycleCtx* ctx = (ConcurrentLifecycleCtx*)raw;
        while (Volatile.Read(ref ctx->GoFlag) == 0)
        {
            Thread.Yield();
        }

        try
        {
            TuioSystem.Shutdown(ref *ctx->State);
        }
        catch
        {
            Interlocked.Increment(ref ctx->ExceptionCount);
        }
    }

    private static unsafe void TestConcurrentLifecyclePollStopAndDoubleShutdown()
    {
        NativeMemoryTracker.ResetStatsForTest();

        for (int iter = 0; iter < 5; iter++)
        {
            var alloc = EngineAllocators.Create(512 * 1024, 64 * 1024, 64 * 1024, 64 * 1024);
            TuioState* tuio = alloc.Persistent.Alloc<TuioState>(1, 64);
            *tuio = default;
            ConcurrentLifecycleCtx* ctx = alloc.Persistent.Alloc<ConcurrentLifecycleCtx>(1, 64);
            *ctx = default;
            Socket? sender = null;

            try
            {
                TuioSystem.Init(ref *tuio, ref alloc.Persistent, log: null, maxReceivers: 4);
                TuioConfig loopbackCfg = TuioConfig.Loopback;
                TuioReceiverHandle h1 = TuioSystem.StartReceiver(ref *tuio, port: 0, in loopbackCfg);
                TuioReceiverHandle h2 = TuioSystem.StartReceiver(ref *tuio, port: 0, in loopbackCfg);
                Assert.True(h1.IsValid && h2.IsValid, $"Concurrent iter {iter}: both receivers started");

                // Push a real UDP packet so Poll/GetCursors/ApplyToInput exercise populated snapshots
                sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                byte[] pkt = new byte[256];
                WriteSingleCursorBundle(pkt, 77, 0.4f, 0.6f, fseq: 1, out int pktLen);
                sender.SendTo(pkt, 0, pktLen, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, TuioSystem.GetBoundPort(in *tuio, h1)));
                Assert.True(WaitForPoll(ref *tuio, h1, timeoutMs: 3000), $"Concurrent iter {iter}: initial packet polled");

                ctx->State = tuio;
                ctx->Handle1 = h1;
                ctx->Handle2 = h2;

                var reader1 = new Thread(ReaderWorkerEntry) { IsBackground = true };
                var reader2 = new Thread(ReaderWorkerEntry) { IsBackground = true };
                var stopper = new Thread(StopReceiverWorkerEntry) { IsBackground = true };
                var starter = new Thread(StartReceiverWorkerEntry) { IsBackground = true };
                var shutdownA = new Thread(ShutdownWorkerEntry) { IsBackground = true };
                var shutdownB = new Thread(ShutdownWorkerEntry) { IsBackground = true };

                nint ctxPtr = (nint)ctx;
                reader1.Start(ctxPtr);
                reader2.Start(ctxPtr);
                stopper.Start(ctxPtr);
                starter.Start(ctxPtr);
                shutdownA.Start(ctxPtr);
                shutdownB.Start(ctxPtr);

                Volatile.Write(ref ctx->GoFlag, 1);

                Assert.True(stopper.Join(TimeSpan.FromSeconds(10)), $"Concurrent iter {iter}: stopper joined");
                Assert.True(starter.Join(TimeSpan.FromSeconds(10)), $"Concurrent iter {iter}: starter joined");
                Assert.True(shutdownA.Join(TimeSpan.FromSeconds(10)), $"Concurrent iter {iter}: shutdownA joined");
                Assert.True(shutdownB.Join(TimeSpan.FromSeconds(10)), $"Concurrent iter {iter}: shutdownB joined");

                Volatile.Write(ref ctx->StopReaders, 1);
                Assert.True(reader1.Join(TimeSpan.FromSeconds(10)), $"Concurrent iter {iter}: reader1 joined");
                Assert.True(reader2.Join(TimeSpan.FromSeconds(10)), $"Concurrent iter {iter}: reader2 joined");

                Assert.Equal(0, Volatile.Read(ref ctx->ExceptionCount), $"Concurrent iter {iter}: zero exceptions across all racing threads");
            }
            finally
            {
                sender?.Dispose();
                TuioSystem.Shutdown(ref *tuio);
                alloc.Dispose();
            }

            Assert.Equal(0L, NativeMemoryTracker.LiveBytes, $"Concurrent iter {iter}: zero native leaks");
            Assert.Equal(0L, NativeMemoryTracker.LiveBlocks, $"Concurrent iter {iter}: zero live native blocks");
        }
    }

    // =========================================================================
    // 14. Socket Receive Error Policy (R2): EINTR Retry vs Fatal Exit
    // =========================================================================

    private static void TestReceiveErrorContinueHelper()
    {
        // Linux/macOS EINTR (SocketError.Interrupted) MUST retry when StopRequested == false, and exit when true
        Assert.True(
            TuioSystem.ShouldContinueAfterReceiveError(SocketError.Interrupted, stopRequested: false),
            "Interrupted retries when stopRequested=false");
        Assert.True(
            !TuioSystem.ShouldContinueAfterReceiveError(SocketError.Interrupted, stopRequested: true),
            "Interrupted exits when stopRequested=true");

        // Transient errors retry when running and exit on stop
        Assert.True(
            TuioSystem.ShouldContinueAfterReceiveError(SocketError.TimedOut, stopRequested: false),
            "TimedOut retries when stopRequested=false");
        Assert.True(
            !TuioSystem.ShouldContinueAfterReceiveError(SocketError.TimedOut, stopRequested: true),
            "TimedOut exits when stopRequested=true");
        Assert.True(
            TuioSystem.ShouldContinueAfterReceiveError(SocketError.ConnectionReset, stopRequested: false),
            "ConnectionReset retries when stopRequested=false");
        Assert.True(
            TuioSystem.ShouldContinueAfterReceiveError(SocketError.WouldBlock, stopRequested: false),
            "WouldBlock retries when stopRequested=false");

        // Fatal socket errors always exit even when stopRequested == false
        Assert.True(
            !TuioSystem.ShouldContinueAfterReceiveError(SocketError.OperationAborted, stopRequested: false),
            "OperationAborted exits when stopRequested=false");
        Assert.True(
            !TuioSystem.ShouldContinueAfterReceiveError(SocketError.Shutdown, stopRequested: false),
            "Shutdown exits when stopRequested=false");
        Assert.True(
            !TuioSystem.ShouldContinueAfterReceiveError(SocketError.NotSocket, stopRequested: false),
            "NotSocket exits when stopRequested=false");
    }

    // =========================================================================
    // 15. Clean Shutdown with LogSystem FirstChanceException Hook Enabled (R4)
    // =========================================================================

    private static unsafe void TestCleanShutdownZeroExceptionsWithHookEnabled()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(1 * 1024 * 1024, 64 * 1024, 64 * 1024, 64 * 1024);
        string tempLogDir = Path.Combine(Path.GetTempPath(), $"bring_tuio_hook_{Guid.NewGuid():N}");
        LogState* log = null;
        bool logStarted = false;

        TuioState tuio = default;
        Socket? sender = null;

        try
        {
            log = alloc.Persistent.Alloc<LogState>(1, 64);
            LogSystem.Start(log, ref alloc.Persistent, appName: "TuioHookTest", directoryOverride: tempLogDir, hookExceptions: true);
            logStarted = true;

            TuioSystem.Init(ref tuio, ref alloc.Persistent, log, maxReceivers: 2);
            TuioConfig loopbackCfg = TuioConfig.Loopback;
            TuioReceiverHandle h1 = TuioSystem.StartReceiver(ref tuio, port: 0, in loopbackCfg);
            TuioReceiverHandle h2 = TuioSystem.StartReceiver(ref tuio, port: 0, in loopbackCfg);
            Assert.True(h1.IsValid && h2.IsValid, "Hook test: both receivers started");

            sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            byte[] sendBuf = new byte[256];
            WriteSingleCursorBundle(sendBuf, 12, 0.3f, 0.7f, fseq: 1, out int len);
            sender.SendTo(sendBuf, 0, len, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, TuioSystem.GetBoundPort(in tuio, h1)));
            sender.SendTo(sendBuf, 0, len, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, TuioSystem.GetBoundPort(in tuio, h2)));
            Assert.True(WaitForPoll(ref tuio, h1, timeoutMs: 5000), "Hook test: receiver 1 polled");
            Assert.True(WaitForPoll(ref tuio, h2, timeoutMs: 5000), "Hook test: receiver 2 polled");

            // Clean StopReceiver + Shutdown must NOT throw ObjectDisposedException on Socket.Receive
            TuioSystem.StopReceiver(ref tuio, h1);
            TuioSystem.Shutdown(ref tuio);

            LogSystem.Flush(log);
            long exceptionsLogged = Volatile.Read(ref log->TotalExceptionsLogged.Value);
            Assert.Equal(0L, exceptionsLogged, "Clean StartReceiver -> UDP -> StopReceiver -> Shutdown logs 0 FirstChanceExceptions");
        }
        finally
        {
            sender?.Dispose();
            TuioSystem.Shutdown(ref tuio);
            if (logStarted)
            {
                LogSystem.Stop(log);
            }

            alloc.Dispose();
            try
            {
                if (Directory.Exists(tempLogDir))
                {
                    Directory.Delete(tempLogDir, recursive: true);
                }
            }
            catch
            {
            }
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after hook-enabled clean shutdown test");
        Assert.Equal(0L, NativeMemoryTracker.LiveBlocks, "Zero live native blocks after hook-enabled clean shutdown test");
    }

    // =========================================================================
    // 16. Same-Frame Focus-Lost Cancelled Edge Preservation (R5)
    // =========================================================================

    private static unsafe void TestInputBridgeFocusLostPreservesCancelledEdge()
    {
        InputState input = default;
        TuioCursor* cursorBuf = stackalloc TuioCursor[2];
        Span<TuioCursor> cursors = new Span<TuioCursor>(cursorBuf, 2);
        cursors[0] = new TuioCursor
        {
            SessionId = 55,
            X = 0.5f,
            Y = 0.5f,
        };

        // Frame 1: cursor begins
        input.BeginFrame();
        Assert.Equal(1, TuioSystem.ApplyCursorsToInput(cursors.Slice(0, 1), ref input, 1920, 1080), "Frame 1 applied cursor");
        Assert.True(input.TryGetTouch(TuioSystem.DefaultTouchDeviceId, 55L, out TouchPoint tp), "Frame 1 touch found");
        Assert.Equal((byte)TouchPhase.Began, (byte)tp.Phase, "Frame 1 phase == Began");

        // Frame 2: BeginFrame -> Stationary -> ApplyFocusLost marks Cancelled -> same-frame ApplyCursorsToInput MUST NOT overwrite Cancelled
        input.BeginFrame();
        InputSystem.ApplyFocusLost(ref input);
        int activeAfterFocusLoss = TuioSystem.ApplyCursorsToInput(cursors.Slice(0, 1), ref input, 1920, 1080);
        Assert.Equal(0, activeAfterFocusLoss, "Zero active TUIO touches on focus-loss frame");
        Assert.Equal(1, input.TouchCount, "Cancelled touch remains readable for 1 frame");
        Assert.Equal(0, input.ActiveTouchCount, "ActiveTouchCount == 0 while Cancelled");
        Assert.True(input.TryGetTouch(TuioSystem.DefaultTouchDeviceId, 55L, out tp), "Cancelled touch readable");
        Assert.Equal((byte)TouchPhase.Cancelled, (byte)tp.Phase, "Same-frame ApplyCursorsToInput preserves TouchPhase.Cancelled");
        Assert.Near(0f, tp.Pressure, 1e-4f, "Cancelled touch pressure stays 0");

        // Frame 3: BeginFrame compacts Cancelled slot, and persistent cursor cleanly fires fresh Began
        input.BeginFrame();
        Assert.Equal(0, input.TouchCount, "Cancelled touch compacted on Frame 3 BeginFrame");
        int activeFrame3 = TuioSystem.ApplyCursorsToInput(cursors.Slice(0, 1), ref input, 1920, 1080);
        Assert.Equal(1, activeFrame3, "Frame 3 cursor re-applied cleanly");
        Assert.True(input.TryGetTouch(TuioSystem.DefaultTouchDeviceId, 55L, out tp), "Frame 3 touch present");
        Assert.Equal((byte)TouchPhase.Began, (byte)tp.Phase, "Frame 3 cleanly re-begins as TouchPhase.Began");
    }

    // =========================================================================
    // 17. Zero-GC LogInterpolatedStringHandler Formatting for TuioReceiverHandle (R6)
    // =========================================================================

    private static unsafe void TestLogZeroGcTuioReceiverHandleFormatting()
    {
        NativeMemoryTracker.ResetStatsForTest();
        var alloc = EngineAllocators.Create(1 * 1024 * 1024, 64 * 1024, 64 * 1024, 64 * 1024);
        string tempLogDir = Path.Combine(Path.GetTempPath(), $"bring_tuio_logfmt_{Guid.NewGuid():N}");
        LogState* log = null;
        bool logStarted = false;

        try
        {
            log = alloc.Persistent.Alloc<LogState>(1, 64);
            LogSystem.Start(log, ref alloc.Persistent, appName: "TuioLogFmt", directoryOverride: tempLogDir, hookExceptions: false);
            logStarted = true;

            TuioReceiverHandle validHandle = TuioReceiverHandle.Create(3u, 2u);
            TuioReceiverHandle invalidHandle = TuioReceiverHandle.Invalid;

            // Warm up JIT for interpolated handler path
            LogSystem.Info(log, $"warmup rx={validHandle} bad={invalidHandle}");
            LogSystem.Flush(log);

            long gcBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 64; i++)
            {
                LogSystem.Info(log, $"rx={validHandle}");
                LogSystem.Info(log, $"rx={invalidHandle}");
            }

            long gcAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, gcAfter - gcBefore, "Logging valid and invalid TuioReceiverHandle allocates 0 GC bytes");

            // Stop and flush LogSystem before File.ReadAllText so Windows does not reject FileShare.Read on the open writer handle
            LogSystem.Stop(log);
            logStarted = false;

            string logPath = Path.Combine(tempLogDir, LogState.DefaultFileName);
            string content = File.ReadAllText(logPath);
            Assert.True(content.Contains("rx=TuioReceiver(3:g2)", StringComparison.Ordinal), "Valid TuioReceiverHandle formatted cleanly");
            Assert.True(content.Contains("rx=TuioReceiver(Invalid)", StringComparison.Ordinal), "Invalid TuioReceiverHandle formatted cleanly");
        }
        finally
        {
            if (logStarted)
            {
                LogSystem.Stop(log);
            }

            alloc.Dispose();
            try
            {
                if (Directory.Exists(tempLogDir))
                {
                    Directory.Delete(tempLogDir, recursive: true);
                }
            }
            catch
            {
            }
        }

        Assert.Equal(0L, NativeMemoryTracker.LiveBytes, "Zero native leaks after TuioReceiverHandle logging test");
        Assert.Equal(0L, NativeMemoryTracker.LiveBlocks, "Zero live native blocks after TuioReceiverHandle logging test");
    }

    // =========================================================================
    // TEST HELPERS
    // =========================================================================

    private static void WriteSingleCursorBundle(
        Span<byte> buffer,
        int sessionId,
        float x,
        float y,
        int fseq,
        out int bytesWritten)
    {
        var writer = new TuioOscWriter(buffer);
        writer.BeginBundle(1UL);
        ReadOnlySpan<int> ids = stackalloc int[] { sessionId };
        writer.Write2DcurAliveElement(ids);
        writer.Write2DcurSetElement(sessionId, x, y, 0f, 0f, 0f);
        writer.Write2DcurFseqElement(fseq);
        Assert.True(!writer.HasOverflow, "Helper TUIO bundle fit in buffer");
        bytesWritten = writer.BytesWritten;
    }

    private static bool WaitForPoll(ref TuioState state, TuioReceiverHandle handle, int timeoutMs)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (TuioSystem.Poll(ref state, handle))
            {
                return true;
            }

            Thread.Sleep(2);
        }

        return false;
    }
}
