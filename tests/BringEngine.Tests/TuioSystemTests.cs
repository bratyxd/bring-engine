using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using BringEngine.Core.Handles;
using BringEngine.Core.Logging;
using BringEngine.Core.Memory;
using BringEngine.Networking;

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
        LogState* log = alloc.Persistent.Alloc<LogState>(1, 64);
        LogSystem.Start(log, ref alloc.Persistent, appName: "TuioTest", directoryOverride: tempLogDir, hookExceptions: false);

        TuioState tuio = default;
        Socket? sender = null;

        try
        {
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
            LogSystem.Stop(log);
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

            // Send a burst of frames and wait for the background receiver thread to enqueue them
            for (int f = 2; f <= 6; f++)
            {
                WriteSingleCursorBundle(udpBuf, 9, 0.1f * f, 0.5f, fseq: f, out udpLen);
                sender.SendTo(udpBuf, 0, udpLen, SocketFlags.None, endpoint);
            }

            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 5000 && TuioSystem.GetStats(in tuio, h).FramesCommitted < 6)
            {
                Thread.Sleep(1);
            }

            Assert.True(TuioSystem.GetStats(in tuio, h).FramesCommitted >= 6, "UDP burst received by background thread");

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

            Assert.True(gotFrame && !gotEmpty && activeCheck && portCheck == port, "UDP Poll state valid");
            Assert.Equal(1, polledCursors, "Polled cursor count == 1");
            Assert.Equal(0, polledObjects, "Polled object count == 0");
            Assert.Equal(6, polledStats.LastFseq, "Latest burst fseq == 6");
            Assert.Equal(0L, gcAfterPoll - gcBeforePoll, "TuioSystem UDP Poll + GetCursors/Objects/Stats allocates 0 GC bytes");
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
