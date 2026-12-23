using System;
using System.Numerics;
using BringEngine.Assets.Data;
using BringEngine.Core.Math;
using BringEngine.Simulation.Camera;
using BringEngine.Simulation.Particles;
using Hexa.NET.ImGui;

namespace BringEditor.Core;

public enum GizmoMode : byte
{
    Translate = 0,
    Rotate = 1,
    Scale = 2,
}

public struct GizmoSettings
{
    public GizmoMode Mode;
    public bool SnapEnabled;
    public float SnapTranslate;
    public float SnapRotateDeg;
    public float SnapScale;
    public bool ShowGrid;
    public bool ShowWireframes;

    public static GizmoSettings Default => new GizmoSettings
    {
        Mode = GizmoMode.Translate,
        SnapEnabled = false,
        SnapTranslate = 0.5f,
        SnapRotateDeg = 15f,
        SnapScale = 0.25f,
        ShowGrid = true,
        ShowWireframes = true,
    };
}

public struct GizmoDragState
{
    public int ActiveAxis; // -1 none, 0=X, 1=Y, 2=Z, 3=XY plane
    public bool IsDragging;
    public Vector2 DragStartMouse;
    public Vec3 StartPosition;
    public Vec3 StartRotationDeg;
    public Vec3 StartScale;
    public float StartAxisParam;
    public float StartAngleRad;
    public Vec3 DragAxisWorld;
    public Vector2 ScreenAxisDir;
    public float WorldUnitsPerPixel;

    public static GizmoDragState None => new GizmoDragState
    {
        ActiveAxis = -1,
    };
}

public struct CameraWireframeGeometry
{
    public CameraProjection Projection;
    public Vec3 Origin;
    public Vec3 Forward;
    public Vec3 Right;
    public Vec3 Up;
    public float Aspect;
    public float PreviewNear;
    public float PreviewFar;
    public float NearHalfW;
    public float NearHalfH;
    public float FarHalfW;
    public float FarHalfH;
    public Vec3 NearBL;
    public Vec3 NearBR;
    public Vec3 NearTR;
    public Vec3 NearTL;
    public Vec3 FarBL;
    public Vec3 FarBR;
    public Vec3 FarTR;
    public Vec3 FarTL;
    public Vec3 UpTipA;
    public Vec3 UpTipB;
    public Vec3 UpTipPeak;
}

/// <summary>
/// Pure math &amp; ImGui <see cref="ImDrawListPtr"/> viewport overlays, picking raycasts,
/// and interactive Translate / Rotate / Scale 3D gizmos.
/// </summary>
public static class ViewportGizmos
{
    public const float DefaultCameraPreviewAspect = 16f / 9f;
    public const float MaxPerspectiveCameraPreviewFar = 12f;
    public const float MaxOrthoCameraPreviewDepth = 12f;

    private const float NearClipW = 0.05f;

    public static bool WorldToScreen(
        Vec3 worldPos,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        out Vector2 screenPos,
        out float clipW)
    {
        Vec4 clip = Mat4.TransformVec4(in viewProj, new Vec4(worldPos, 1f));
        clipW = clip.W;
        if (!float.IsFinite(clip.W) || clip.W <= NearClipW)
        {
            screenPos = Vector2.Zero;
            return false;
        }

        float invW = 1f / clip.W;
        float ndcX = clip.X * invW;
        float ndcY = clip.Y * invW;
        screenPos = new Vector2(
            vpMin.X + (ndcX * 0.5f + 0.5f) * vpSize.X,
            vpMin.Y + (0.5f - ndcY * 0.5f) * vpSize.Y);
        return true;
    }

    /// <summary>
    /// Projects a 3D line segment to viewport screen coordinates with exact near-plane clipping (<c>clip.W &gt;= NearClipW</c>)
    /// so lines crossing behind the camera never invert or streak across the screen.
    /// </summary>
    public static bool TryProjectClippedSegment(
        Vec3 a,
        Vec3 b,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        out Vector2 sa,
        out Vector2 sb)
    {
        Vec4 ca = Mat4.TransformVec4(in viewProj, new Vec4(a, 1f));
        Vec4 cb = Mat4.TransformVec4(in viewProj, new Vec4(b, 1f));

        bool aIn = ca.W >= NearClipW;
        bool bIn = cb.W >= NearClipW;
        if (!aIn && !bIn)
        {
            sa = Vector2.Zero;
            sb = Vector2.Zero;
            return false;
        }

        if (!aIn)
        {
            float t = (NearClipW - ca.W) / (cb.W - ca.W);
            ca = Vec4.Lerp(ca, cb, t);
        }
        else if (!bIn)
        {
            float t = (NearClipW - cb.W) / (ca.W - cb.W);
            cb = Vec4.Lerp(cb, ca, t);
        }

        float invWa = 1f / ca.W;
        float invWb = 1f / cb.W;
        sa = new Vector2(
            vpMin.X + (ca.X * invWa * 0.5f + 0.5f) * vpSize.X,
            vpMin.Y + (0.5f - ca.Y * invWa * 0.5f) * vpSize.Y);
        sb = new Vector2(
            vpMin.X + (cb.X * invWb * 0.5f + 0.5f) * vpSize.X,
            vpMin.Y + (0.5f - cb.Y * invWb * 0.5f) * vpSize.Y);
        return true;
    }

    public static void ScreenToRay(
        Vector2 mousePos,
        Vector2 vpMin,
        Vector2 vpSize,
        in Mat4 invViewProj,
        out Vec3 origin,
        out Vec3 dir)
    {
        float w = vpSize.X > 1f ? vpSize.X : 1f;
        float h = vpSize.Y > 1f ? vpSize.Y : 1f;
        float ndcX = ((mousePos.X - vpMin.X) / w) * 2f - 1f;
        float ndcY = 1f - ((mousePos.Y - vpMin.Y) / h) * 2f;

        Vec4 nearW = Mat4.TransformVec4(in invViewProj, new Vec4(ndcX, ndcY, 0f, 1f));
        Vec4 farW = Mat4.TransformVec4(in invViewProj, new Vec4(ndcX, ndcY, 1f, 1f));

        Vec3 p0 = new Vec3(nearW.X, nearW.Y, nearW.Z) / (DetMath.Abs(nearW.W) > 1e-6f ? nearW.W : 1f);
        Vec3 p1 = new Vec3(farW.X, farW.Y, farW.Z) / (DetMath.Abs(farW.W) > 1e-6f ? farW.W : 1f);
        origin = p0;
        dir = (p1 - p0).Normalized();
    }

    /// <summary>
    /// Unprojects viewport screen coordinates into a world ray for both perspective and orthographic cameras.
    /// For orthographic cameras, emits exact parallel rays originating at the cursor's near-plane world position
    /// along <see cref="CameraData.Forward"/> (never converging to the camera eye).
    /// </summary>
    public static void ScreenToWorldRay(
        in CameraData cam,
        Vector2 mousePos,
        Vector2 vpMin,
        Vector2 vpSize,
        out Vec3 origin,
        out Vec3 dir)
    {
        if (cam.Projection == CameraProjection.Orthographic)
        {
            float w = vpSize.X > 1f ? vpSize.X : 1f;
            float h = vpSize.Y > 1f ? vpSize.Y : 1f;
            float ndcX = ((mousePos.X - vpMin.X) / w) * 2f - 1f;
            float ndcY = 1f - ((mousePos.Y - vpMin.Y) / h) * 2f;

            float orthoH = (float.IsFinite(cam.OrthoHeight) && cam.OrthoHeight > 1e-4f) ? cam.OrthoHeight : 1f;
            float halfH = orthoH * 0.5f;
            float halfW = halfH * (w / h);

            Vec3 right = cam.Right.LengthSq() > 1e-6f ? cam.Right.Normalized() : Vec3.UnitX;
            Vec3 up = cam.CameraUp.LengthSq() > 1e-6f ? cam.CameraUp.Normalized() : Vec3.UnitY;
            Vec3 fwd = cam.Forward.LengthSq() > 1e-6f ? cam.Forward.Normalized() : Vec3.Forward;
            float near = float.IsFinite(cam.NearPlane) ? cam.NearPlane : -100f;

            origin = cam.ShakenPosition + right * (ndcX * halfW) + up * (ndcY * halfH) + fwd * near;
            dir = fwd;
            return;
        }

        ScreenToRay(mousePos, vpMin, vpSize, in cam.InvViewProjMatrix, out origin, out dir);
    }

    /// <summary>
    /// Intersects a world-space ray against an oriented local-space AABB defined in <paramref name="worldMat"/> space.
    /// Guarantees a minimum world-space Z thickness of <paramref name="minWorldHalfZ"/> so flat 2D quads pick reliably
    /// in both orthographic and perspective views while returning exact world-space hit distance <paramref name="tHit"/>.
    /// </summary>
    private static bool IsFiniteVec3(Vec3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    public static bool RayIntersectsLocalAabb(
        Vec3 rayOrigin,
        Vec3 rayDir,
        in Mat4 worldMat,
        Vec3 localMin,
        Vec3 localMax,
        float minWorldHalfZ,
        out float tHit)
    {
        if (!IsFiniteVec3(rayOrigin) || !IsFiniteVec3(rayDir) || !IsFiniteVec3(localMin) || !IsFiniteVec3(localMax))
        {
            tHit = 0f;
            return false;
        }

        Vec3 c0 = new Vec3(worldMat.C0.X, worldMat.C0.Y, worldMat.C0.Z);
        Vec3 c1 = new Vec3(worldMat.C1.X, worldMat.C1.Y, worldMat.C1.Z);
        Vec3 c2 = new Vec3(worldMat.C2.X, worldMat.C2.Y, worldMat.C2.Z);

        Mat4 pickMat = worldMat;
        float zScale = c2.Length();
        if (zScale <= 1e-5f)
        {
            Vec3 cross = Vec3.Cross(c0, c1);
            float crossLen = cross.Length();
            if (crossLen > 1e-6f)
            {
                Vec3 unitZ = cross / crossLen;
                pickMat.C2 = new Vec4(unitZ, 0f);
                zScale = 1f;
            }
        }

        Vec3 pickMin = Vec3.Min(localMin, localMax);
        Vec3 pickMax = Vec3.Max(localMin, localMax);
        if (minWorldHalfZ > 0f && zScale > 1e-5f)
        {
            float zCenter = (pickMin.Z + pickMax.Z) * 0.5f;
            float zHalf = MathF.Max((pickMax.Z - pickMin.Z) * 0.5f, minWorldHalfZ / zScale);
            pickMin.Z = zCenter - zHalf;
            pickMax.Z = zCenter + zHalf;
        }

        if (Mat4.TryInvert(in pickMat, out Mat4 invWorld))
        {
            Vec3 localOrigin = Mat4.TransformPoint(in invWorld, rayOrigin);
            Vec3 localDir = Mat4.TransformVector(in invWorld, rayDir);
            return RayIntersectsAabb(localOrigin, localDir, pickMin, pickMax, out tHit);
        }

        // Fallback for degenerate zero-X/Y scale matrices: conservative world AABB
        Vec3 cCorner = Mat4.TransformPoint(in worldMat, new Vec3(pickMin.X, pickMin.Y, pickMin.Z));
        Vec3 wMin = cCorner;
        Vec3 wMax = cCorner;
        for (int corner = 1; corner < 8; corner++)
        {
            Vec3 p = new Vec3(
                (corner & 1) != 0 ? pickMax.X : pickMin.X,
                (corner & 2) != 0 ? pickMax.Y : pickMin.Y,
                (corner & 4) != 0 ? pickMax.Z : pickMin.Z);
            Vec3 wp = Mat4.TransformPoint(in worldMat, p);
            wMin = Vec3.Min(wMin, wp);
            wMax = Vec3.Max(wMax, wp);
        }

        if (minWorldHalfZ > 0f)
        {
            float zc = (wMin.Z + wMax.Z) * 0.5f;
            float zh = MathF.Max((wMax.Z - wMin.Z) * 0.5f, minWorldHalfZ);
            wMin.Z = zc - zh;
            wMax.Z = zc + zh;
        }

        return RayIntersectsAabb(rayOrigin, rayDir, wMin, wMax, out tHit);
    }

    public static bool RayIntersectsAabb(Vec3 origin, Vec3 dir, Vec3 min, Vec3 max, out float tHit)
    {
        if (!IsFiniteVec3(origin) || !IsFiniteVec3(dir) || !IsFiniteVec3(min) || !IsFiniteVec3(max))
        {
            tHit = 0f;
            return false;
        }

        float tMin = 0f;
        float tMax = 1e9f;

        if (!SlabTest(origin.X, dir.X, min.X, max.X, ref tMin, ref tMax) ||
            !SlabTest(origin.Y, dir.Y, min.Y, max.Y, ref tMin, ref tMax) ||
            !SlabTest(origin.Z, dir.Z, min.Z, max.Z, ref tMin, ref tMax))
        {
            tHit = 0f;
            return false;
        }

        tHit = tMin;
        return true;
    }

    private static bool SlabTest(float o, float d, float minVal, float maxVal, ref float tMin, ref float tMax)
    {
        if (DetMath.Abs(d) < 1e-7f)
        {
            return o >= minVal && o <= maxVal;
        }

        float invD = 1f / d;
        float t0 = (minVal - o) * invD;
        float t1 = (maxVal - o) * invD;
        if (t0 > t1)
        {
            float tmp = t0;
            t0 = t1;
            t1 = tmp;
        }

        if (t0 > tMin)
        {
            tMin = t0;
        }

        if (t1 < tMax)
        {
            tMax = t1;
        }

        return tMax >= tMin;
    }

    public static bool RayIntersectsSphere(Vec3 origin, Vec3 dir, Vec3 center, float radius, out float tHit)
    {
        if (!IsFiniteVec3(origin) || !IsFiniteVec3(dir) || !IsFiniteVec3(center) || !float.IsFinite(radius) || radius < 0f)
        {
            tHit = 0f;
            return false;
        }

        Vec3 oc = origin - center;
        float b = Vec3.Dot(oc, dir);
        float c = Vec3.Dot(oc, oc) - radius * radius;
        float disc = b * b - c;
        if (disc < 0f)
        {
            tHit = 0f;
            return false;
        }

        float sqrtD = DetMath.Sqrt(disc);
        float t = -b - sqrtD;
        if (t < 0f)
        {
            t = -b + sqrtD;
        }

        if (t < 0f)
        {
            tHit = 0f;
            return false;
        }

        tHit = t;
        return true;
    }

    public static float SnapValue(float value, float step)
    {
        if (step <= 1e-5f)
        {
            return value;
        }

        return MathF.Round(value / step) * step;
    }

    public static float PointToSegmentDistanceSq(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float lenSq = ab.LengthSquared();
        if (lenSq < 1e-6f)
        {
            return Vector2.DistanceSquared(p, a);
        }

        float t = Math.Clamp(Vector2.Dot(p - a, ab) / lenSq, 0f, 1f);
        Vector2 proj = a + ab * t;
        return Vector2.DistanceSquared(p, proj);
    }

    public static void DrawLine3D(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        Vec3 a,
        Vec3 b,
        uint color,
        float thickness = 1.0f)
    {
        if (TryProjectClippedSegment(a, b, in viewProj, vpMin, vpSize, out Vector2 sa, out Vector2 sb))
        {
            draw.AddLine(sa, sb, color, thickness);
        }
    }

    public static void DrawGroundGrid(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        int halfExtent = 12,
        float spacing = 1.0f)
    {
        uint minorCol = ImGuiFieldHelpers.PackRgba(95, 108, 128, 58);
        uint majorCol = ImGuiFieldHelpers.PackRgba(120, 138, 165, 95);
        uint xAxisCol = ImGuiFieldHelpers.PackRgba(235, 78, 78, 180);
        uint zAxisCol = ImGuiFieldHelpers.PackRgba(78, 150, 245, 180);

        float extent = halfExtent * spacing;
        for (int i = -halfExtent; i <= halfExtent; i++)
        {
            float coord = i * spacing;
            bool major = (i % 4) == 0;
            uint colX = i == 0 ? xAxisCol : (major ? majorCol : minorCol);
            uint colZ = i == 0 ? zAxisCol : (major ? majorCol : minorCol);
            float thickX = i == 0 ? 1.8f : 1.0f;
            float thickZ = i == 0 ? 1.8f : 1.0f;

            DrawLine3D(draw, in viewProj, vpMin, vpSize, new Vec3(-extent, 0f, coord), new Vec3(extent, 0f, coord), colX, thickX);
            DrawLine3D(draw, in viewProj, vpMin, vpSize, new Vec3(coord, 0f, -extent), new Vec3(coord, 0f, extent), colZ, thickZ);
        }
    }

    public static float ComputeXYGridSpacing(float orthoHeight, float viewportHeight)
    {
        float safeOrtho = (float.IsFinite(orthoHeight) && orthoHeight > 1e-3f) ? orthoHeight : 10f;
        float safeVpH = (float.IsFinite(viewportHeight) && viewportHeight > 1f) ? viewportHeight : 540f;
        float targetCellsY = Math.Max(1f, safeVpH / 40f);
        float rawStep = safeOrtho / targetCellsY;

        float spacing = 0.125f;
        while (spacing < rawStep && spacing < 64f)
        {
            spacing *= 2f;
        }

        return spacing;
    }

    public static void DrawXYGrid(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        Vec2 cameraCenter,
        float orthoHeight)
    {
        float safeVpW = (float.IsFinite(vpSize.X) && vpSize.X > 1f) ? vpSize.X : 1f;
        float safeVpH = (float.IsFinite(vpSize.Y) && vpSize.Y > 1f) ? vpSize.Y : 1f;
        float safeOrtho = (float.IsFinite(orthoHeight) && orthoHeight > 1e-3f) ? orthoHeight : 10f;
        float cx = float.IsFinite(cameraCenter.X) ? cameraCenter.X : 0f;
        float cy = float.IsFinite(cameraCenter.Y) ? cameraCenter.Y : 0f;

        float aspect = safeVpW / safeVpH;
        float halfH = safeOrtho * 0.5f;
        float halfW = halfH * aspect;

        float spacing = ComputeXYGridSpacing(safeOrtho, safeVpH);
        while (((halfW * 2f) / spacing > 160f || (halfH * 2f) / spacing > 160f) && spacing < 256f)
        {
            spacing *= 2f;
        }

        double minXd = cx - halfW;
        double maxXd = cx + halfW;
        double minYd = cy - halfH;
        double maxYd = cy + halfH;

        long minIx = (long)Math.Floor(minXd / spacing) - 1L;
        long maxIx = (long)Math.Ceiling(maxXd / spacing) + 1L;
        long minIy = (long)Math.Floor(minYd / spacing) - 1L;
        long maxIy = (long)Math.Ceiling(maxYd / spacing) + 1L;

        // Hard safety clamp against degenerate extreme coordinates
        if (maxIx - minIx > 200L)
        {
            long mid = (minIx + maxIx) / 2L;
            minIx = mid - 100L;
            maxIx = mid + 100L;
        }

        if (maxIy - minIy > 200L)
        {
            long mid = (minIy + maxIy) / 2L;
            minIy = mid - 100L;
            maxIy = mid + 100L;
        }

        uint minorCol = ImGuiFieldHelpers.PackRgba(95, 108, 128, 52);
        uint majorCol = ImGuiFieldHelpers.PackRgba(120, 138, 165, 92);
        uint xAxisCol = ImGuiFieldHelpers.PackRgba(235, 78, 78, 190);
        uint yAxisCol = ImGuiFieldHelpers.PackRgba(82, 220, 110, 190);

        float x0 = (float)(minIx * (double)spacing);
        float x1 = (float)(maxIx * (double)spacing);
        float y0 = (float)(minIy * (double)spacing);
        float y1 = (float)(maxIy * (double)spacing);

        for (long ix = minIx; ix <= maxIx; ix++)
        {
            float x = (float)(ix * (double)spacing);
            bool major = (ix % 4L) == 0L;
            uint col = ix == 0L ? yAxisCol : (major ? majorCol : minorCol);
            float thick = ix == 0L ? 1.8f : (major ? 1.1f : 1.0f);
            DrawLine3D(draw, in viewProj, vpMin, vpSize, new Vec3(x, y0, 0f), new Vec3(x, y1, 0f), col, thick);
        }

        for (long iy = minIy; iy <= maxIy; iy++)
        {
            float y = (float)(iy * (double)spacing);
            bool major = (iy % 4L) == 0L;
            uint col = iy == 0L ? xAxisCol : (major ? majorCol : minorCol);
            float thick = iy == 0L ? 1.8f : (major ? 1.1f : 1.0f);
            DrawLine3D(draw, in viewProj, vpMin, vpSize, new Vec3(x0, y, 0f), new Vec3(x1, y, 0f), col, thick);
        }
    }

    public static void DrawAxisTriad(ImDrawListPtr draw, in Mat4 viewMatrix, Vector2 vpMin, Vector2 vpSize)
    {
        DrawAxisTriad(draw, in viewMatrix, vpMin, vpSize, is2DMode: false);
    }

    public static void DrawAxisTriad(ImDrawListPtr draw, in Mat4 viewMatrix, Vector2 vpMin, Vector2 vpSize, bool is2DMode)
    {
        Vector2 center = new Vector2(vpMin.X + vpSize.X - 46f, vpMin.Y + 46f);
        const float Len = 26f;

        draw.AddCircleFilled(center, 34f, ImGuiFieldHelpers.PackRgba(16, 20, 28, 165), 24);
        draw.AddCircle(center, 34f, ImGuiFieldHelpers.PackRgba(70, 82, 102, 140), 24, 1f);

        Vec3 vx = Mat4.TransformVector(in viewMatrix, Vec3.UnitX);
        Vec3 vy = Mat4.TransformVector(in viewMatrix, Vec3.UnitY);

        DrawTriadAxis(draw, center, vx, Len, ImGuiFieldHelpers.PackRgba(240, 80, 80, 255), "X");
        DrawTriadAxis(draw, center, vy, Len, ImGuiFieldHelpers.PackRgba(90, 225, 110, 255), "Y");
        if (!is2DMode)
        {
            Vec3 vz = Mat4.TransformVector(in viewMatrix, Vec3.UnitZ);
            DrawTriadAxis(draw, center, vz, Len, ImGuiFieldHelpers.PackRgba(80, 155, 250, 255), "Z");
        }
        else
        {
            draw.AddCircleFilled(center, 3.0f, ImGuiFieldHelpers.PackRgba(175, 200, 230, 215), 10);
        }
    }

    private static void DrawTriadAxis(ImDrawListPtr draw, Vector2 center, Vec3 viewDir, float len, uint col, string label)
    {
        Vector2 tip = center + new Vector2(viewDir.X * len, -viewDir.Y * len);
        draw.AddLine(center, tip, col, 2.0f);
        draw.AddCircleFilled(tip, 3.0f, col, 8);
        draw.AddText(tip + new Vector2(4f, -7f), col, label);
    }

    public static void DrawWireBox(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        Vec3 center,
        Vec3 halfExtents,
        Quat rot,
        uint color,
        float thickness = 1.5f)
    {
        Span<Vec3> c = stackalloc Vec3[8];
        for (int i = 0; i < 8; i++)
        {
            float sx = (i & 1) != 0 ? halfExtents.X : -halfExtents.X;
            float sy = (i & 2) != 0 ? halfExtents.Y : -halfExtents.Y;
            float sz = (i & 4) != 0 ? halfExtents.Z : -halfExtents.Z;
            c[i] = center + rot.Rotate(new Vec3(sx, sy, sz));
        }

        // Bottom 4 edges (y-)
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[0], c[1], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[1], c[5], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[5], c[4], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[4], c[0], color, thickness);

        // Top 4 edges (y+)
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[2], c[3], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[3], c[7], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[7], c[6], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[6], c[2], color, thickness);

        // Vertical 4 edges
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[0], c[2], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[1], c[3], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[5], c[7], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[4], c[6], color, thickness);
    }

    public static void DrawWireBoxMatrix(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        in Mat4 worldMatrix,
        float minWorldHalfExtent,
        float halfExtentScale,
        uint color,
        float thickness = 1.5f)
    {
        Vec3 ax = new Vec3(worldMatrix.C0.X, worldMatrix.C0.Y, worldMatrix.C0.Z);
        Vec3 ay = new Vec3(worldMatrix.C1.X, worldMatrix.C1.Y, worldMatrix.C1.Z);
        Vec3 az = new Vec3(worldMatrix.C2.X, worldMatrix.C2.Y, worldMatrix.C2.Z);
        float lx = ax.Length();
        float ly = ay.Length();
        float lz = az.Length();

        Vec3 ex = (lx > 1e-4f ? ax / lx : Vec3.UnitX) * Math.Max(minWorldHalfExtent, lx * halfExtentScale);
        Vec3 ey = (ly > 1e-4f ? ay / ly : Vec3.UnitY) * Math.Max(minWorldHalfExtent, ly * halfExtentScale);
        Vec3 ez = (lz > 1e-4f ? az / lz : Vec3.UnitZ) * Math.Max(minWorldHalfExtent, lz * halfExtentScale);
        Vec3 center = new Vec3(worldMatrix.C3.X, worldMatrix.C3.Y, worldMatrix.C3.Z);

        Span<Vec3> c = stackalloc Vec3[8];
        for (int i = 0; i < 8; i++)
        {
            Vec3 sx = (i & 1) != 0 ? ex : -ex;
            Vec3 sy = (i & 2) != 0 ? ey : -ey;
            Vec3 sz = (i & 4) != 0 ? ez : -ez;
            c[i] = center + sx + sy + sz;
        }

        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[0], c[1], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[1], c[5], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[5], c[4], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[4], c[0], color, thickness);

        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[2], c[3], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[3], c[7], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[7], c[6], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[6], c[2], color, thickness);

        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[0], c[2], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[1], c[3], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[5], c[7], color, thickness);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, c[4], c[6], color, thickness);
    }

    public static void DrawWireLocalBounds(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        in Mat4 worldMatrix,
        Vec3 localMin,
        Vec3 localMax,
        uint color,
        float thickness = 1.5f,
        bool drawPivotCrosshair = false)
    {
        Vec3 bMin = Vec3.Min(localMin, localMax);
        Vec3 bMax = Vec3.Max(localMin, localMax);

        if (MathF.Abs(bMax.Z - bMin.Z) <= 1e-4f)
        {
            float z = (bMin.Z + bMax.Z) * 0.5f;
            Vec3 p0 = Mat4.TransformPoint(in worldMatrix, new Vec3(bMin.X, bMin.Y, z));
            Vec3 p1 = Mat4.TransformPoint(in worldMatrix, new Vec3(bMax.X, bMin.Y, z));
            Vec3 p2 = Mat4.TransformPoint(in worldMatrix, new Vec3(bMax.X, bMax.Y, z));
            Vec3 p3 = Mat4.TransformPoint(in worldMatrix, new Vec3(bMin.X, bMax.Y, z));

            DrawLine3D(draw, in viewProj, vpMin, vpSize, p0, p1, color, thickness);
            DrawLine3D(draw, in viewProj, vpMin, vpSize, p1, p2, color, thickness);
            DrawLine3D(draw, in viewProj, vpMin, vpSize, p2, p3, color, thickness);
            DrawLine3D(draw, in viewProj, vpMin, vpSize, p3, p0, color, thickness);
        }
        else
        {
            Span<Vec3> c = stackalloc Vec3[8];
            for (int i = 0; i < 8; i++)
            {
                Vec3 local = new Vec3(
                    (i & 1) != 0 ? bMax.X : bMin.X,
                    (i & 2) != 0 ? bMax.Y : bMin.Y,
                    (i & 4) != 0 ? bMax.Z : bMin.Z);
                c[i] = Mat4.TransformPoint(in worldMatrix, local);
            }

            DrawLine3D(draw, in viewProj, vpMin, vpSize, c[0], c[1], color, thickness);
            DrawLine3D(draw, in viewProj, vpMin, vpSize, c[1], c[5], color, thickness);
            DrawLine3D(draw, in viewProj, vpMin, vpSize, c[5], c[4], color, thickness);
            DrawLine3D(draw, in viewProj, vpMin, vpSize, c[4], c[0], color, thickness);

            DrawLine3D(draw, in viewProj, vpMin, vpSize, c[2], c[3], color, thickness);
            DrawLine3D(draw, in viewProj, vpMin, vpSize, c[3], c[7], color, thickness);
            DrawLine3D(draw, in viewProj, vpMin, vpSize, c[7], c[6], color, thickness);
            DrawLine3D(draw, in viewProj, vpMin, vpSize, c[6], c[2], color, thickness);

            DrawLine3D(draw, in viewProj, vpMin, vpSize, c[0], c[2], color, thickness);
            DrawLine3D(draw, in viewProj, vpMin, vpSize, c[1], c[3], color, thickness);
            DrawLine3D(draw, in viewProj, vpMin, vpSize, c[5], c[7], color, thickness);
            DrawLine3D(draw, in viewProj, vpMin, vpSize, c[4], c[6], color, thickness);
        }

        if (drawPivotCrosshair)
        {
            Vec3 pivotWorld = new Vec3(worldMatrix.C3.X, worldMatrix.C3.Y, worldMatrix.C3.Z);
            if (WorldToScreen(pivotWorld, in viewProj, vpMin, vpSize, out Vector2 pivot2D, out _))
            {
                const float CrossR = 5f;
                uint pivotCol = ImGuiFieldHelpers.PackRgba(255, 232, 92, 235);
                draw.AddLine(new Vector2(pivot2D.X - CrossR, pivot2D.Y), new Vector2(pivot2D.X + CrossR, pivot2D.Y), pivotCol, 1.4f);
                draw.AddLine(new Vector2(pivot2D.X, pivot2D.Y - CrossR), new Vector2(pivot2D.X, pivot2D.Y + CrossR), pivotCol, 1.4f);
            }
        }
    }

    /// <summary>
    /// Computes finite world-space framing wireframe corners for a placed <see cref="LevelObjectKind.Camera"/>,
    /// matching <see cref="CameraSystem.UpdateAll"/> conventions (full-height <c>OrthoHeight</c> for orthographic cameras,
    /// vertical FOV for perspective cameras, forward along <c>-C2</c>, clamped preview far distance).
    /// </summary>
    public static CameraWireframeGeometry ComputeCameraWireframe(
        in Mat4 worldMatrix,
        CameraProjection projection,
        float fovOrOrtho,
        float nearPlane,
        float farPlane,
        float aspect = DefaultCameraPreviewAspect)
    {
        float safeAspect = (float.IsFinite(aspect) && aspect > 1e-3f) ? aspect : DefaultCameraPreviewAspect;
        Vec3 origin = new Vec3(worldMatrix.C3.X, worldMatrix.C3.Y, worldMatrix.C3.Z);
        if (!float.IsFinite(origin.X) || !float.IsFinite(origin.Y) || !float.IsFinite(origin.Z))
        {
            origin = Vec3.Zero;
        }

        Vec3 rawFwd = new Vec3(-worldMatrix.C2.X, -worldMatrix.C2.Y, -worldMatrix.C2.Z);
        Vec3 forward = (float.IsFinite(rawFwd.X) && float.IsFinite(rawFwd.Y) && float.IsFinite(rawFwd.Z) && rawFwd.LengthSq() > 1e-8f)
            ? rawFwd.Normalized()
            : Vec3.Forward;

        Vec3 rawUp = new Vec3(worldMatrix.C1.X, worldMatrix.C1.Y, worldMatrix.C1.Z);
        Vec3 upHint = (float.IsFinite(rawUp.X) && float.IsFinite(rawUp.Y) && float.IsFinite(rawUp.Z) && rawUp.LengthSq() > 1e-8f)
            ? rawUp.Normalized()
            : Vec3.Up;

        Vec3 right = Vec3.Cross(forward, upHint);
        if (right.LengthSq() <= 1e-8f)
        {
            right = Vec3.Cross(forward, Vec3.UnitX);
        }

        if (right.LengthSq() <= 1e-8f)
        {
            right = Vec3.Cross(forward, Vec3.UnitZ);
        }

        right = right.Normalized();
        Vec3 up = Vec3.Cross(right, forward).Normalized();

        float previewNear;
        float previewFar;
        float nearHalfH;
        float nearHalfW;
        float farHalfH;
        float farHalfW;

        if (projection == CameraProjection.Orthographic)
        {
            float orthoH = (float.IsFinite(fovOrOrtho) && fovOrOrtho > 1e-4f) ? fovOrOrtho : 10f;
            float near = float.IsFinite(nearPlane) ? nearPlane : -100f;
            float rawFar = (float.IsFinite(farPlane) && farPlane > near + 1e-3f) ? farPlane : near + 500f;

            previewNear = Math.Clamp(near, -MaxOrthoCameraPreviewDepth, MaxOrthoCameraPreviewDepth);
            float maxFar = MathF.Max(MaxOrthoCameraPreviewDepth, previewNear + 4.0f);
            previewFar = MathF.Min(rawFar, maxFar);
            if (previewFar <= previewNear + 1e-3f)
            {
                previewFar = previewNear + 1.0f;
            }

            nearHalfH = orthoH * 0.5f;
            nearHalfW = nearHalfH * safeAspect;
            farHalfH = nearHalfH;
            farHalfW = nearHalfW;
        }
        else
        {
            float fovDeg = (float.IsFinite(fovOrOrtho) && fovOrOrtho > 0f) ? Math.Clamp(fovOrOrtho, 1f, 179f) : 60f;
            float near = (float.IsFinite(nearPlane) && nearPlane > 1e-4f) ? nearPlane : 0.1f;
            float rawFar = (float.IsFinite(farPlane) && farPlane > near + 1e-3f) ? farPlane : near + 500f;

            previewNear = near;
            float maxFar = MathF.Max(MaxPerspectiveCameraPreviewFar, previewNear + 4.0f);
            previewFar = MathF.Min(rawFar, maxFar);
            if (previewFar <= previewNear + 1e-3f)
            {
                previewFar = previewNear + 1.0f;
            }

            float tanHalfFov = DetMath.Tan(fovDeg * 0.5f * DetMath.Deg2Rad);
            nearHalfH = previewNear * tanHalfFov;
            nearHalfW = nearHalfH * safeAspect;
            farHalfH = previewFar * tanHalfFov;
            farHalfW = farHalfH * safeAspect;
        }

        Vec3 nearCenter = origin + forward * previewNear;
        Vec3 farCenter = origin + forward * previewFar;

        Vec3 nearBL = nearCenter - right * nearHalfW - up * nearHalfH;
        Vec3 nearBR = nearCenter + right * nearHalfW - up * nearHalfH;
        Vec3 nearTR = nearCenter + right * nearHalfW + up * nearHalfH;
        Vec3 nearTL = nearCenter - right * nearHalfW + up * nearHalfH;

        Vec3 farBL = farCenter - right * farHalfW - up * farHalfH;
        Vec3 farBR = farCenter + right * farHalfW - up * farHalfH;
        Vec3 farTR = farCenter + right * farHalfW + up * farHalfH;
        Vec3 farTL = farCenter - right * farHalfW + up * farHalfH;

        // Small Up-direction chevron above the top edge of the far framing rectangle
        float triHalfW = Math.Clamp(farHalfW * 0.14f, 0.15f, 1.5f);
        float triHeight = Math.Clamp(farHalfH * 0.16f, 0.15f, 1.4f);
        float triGap = Math.Clamp(farHalfH * 0.04f, 0.04f, 0.35f);
        Vec3 farTopMid = farCenter + up * (farHalfH + triGap);
        Vec3 upTipA = farTopMid - right * triHalfW;
        Vec3 upTipB = farTopMid + right * triHalfW;
        Vec3 upTipPeak = farTopMid + up * triHeight;

        return new CameraWireframeGeometry
        {
            Projection = projection,
            Origin = origin,
            Forward = forward,
            Right = right,
            Up = up,
            Aspect = safeAspect,
            PreviewNear = previewNear,
            PreviewFar = previewFar,
            NearHalfW = nearHalfW,
            NearHalfH = nearHalfH,
            FarHalfW = farHalfW,
            FarHalfH = farHalfH,
            NearBL = nearBL,
            NearBR = nearBR,
            NearTR = nearTR,
            NearTL = nearTL,
            FarBL = farBL,
            FarBR = farBR,
            FarTR = farTR,
            FarTL = farTL,
            UpTipA = upTipA,
            UpTipB = upTipB,
            UpTipPeak = upTipPeak,
        };
    }

    public static void DrawCameraWireframe(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        in Mat4 worldMatrix,
        in LevelObjectData camObj,
        bool selected,
        bool isActiveScene,
        float aspect = DefaultCameraPreviewAspect)
    {
        CameraWireframeGeometry geom = ComputeCameraWireframe(
            in worldMatrix,
            camObj.CameraProjection,
            camObj.CameraFovOrOrtho,
            camObj.CameraNear,
            camObj.CameraFar,
            aspect);

        // Draw camera body at camera origin using orthonormal camera basis
        Mat4 bodyMat = new Mat4
        {
            C0 = new Vec4(geom.Right, 0f),
            C1 = new Vec4(geom.Up, 0f),
            C2 = new Vec4(-geom.Forward, 0f),
            C3 = new Vec4(geom.Origin, 1f),
        };

        uint bodyCol = selected
            ? ImGuiFieldHelpers.PackRgba(100, 232, 255, 255)
            : ImGuiFieldHelpers.PackRgba(120, 185, 230, isActiveScene ? (byte)175 : (byte)120);
        uint frustumCol = selected
            ? ImGuiFieldHelpers.PackRgba(96, 228, 255, 235)
            : ImGuiFieldHelpers.PackRgba(120, 185, 230, isActiveScene ? (byte)92 : (byte)58);
        float bodyThick = selected ? 1.8f : 1.3f;
        float frustumThick = selected ? 1.7f : 1.0f;

        DrawWireLocalBounds(
            draw,
            in viewProj,
            vpMin,
            vpSize,
            in bodyMat,
            new Vec3(-0.38f, -0.25f, -0.45f),
            new Vec3(0.38f, 0.25f, 0.45f),
            bodyCol,
            bodyThick);

        // Near rectangle
        DrawLine3D(draw, in viewProj, vpMin, vpSize, geom.NearBL, geom.NearBR, frustumCol, frustumThick);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, geom.NearBR, geom.NearTR, frustumCol, frustumThick);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, geom.NearTR, geom.NearTL, frustumCol, frustumThick);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, geom.NearTL, geom.NearBL, frustumCol, frustumThick);

        // Far rectangle
        DrawLine3D(draw, in viewProj, vpMin, vpSize, geom.FarBL, geom.FarBR, frustumCol, frustumThick);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, geom.FarBR, geom.FarTR, frustumCol, frustumThick);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, geom.FarTR, geom.FarTL, frustumCol, frustumThick);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, geom.FarTL, geom.FarBL, frustumCol, frustumThick);

        // 4 side rails connecting near and far planes
        DrawLine3D(draw, in viewProj, vpMin, vpSize, geom.NearBL, geom.FarBL, frustumCol, frustumThick);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, geom.NearBR, geom.FarBR, frustumCol, frustumThick);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, geom.NearTR, geom.FarTR, frustumCol, frustumThick);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, geom.NearTL, geom.FarTL, frustumCol, frustumThick);

        // Up-direction indicator triangle
        DrawLine3D(draw, in viewProj, vpMin, vpSize, geom.UpTipA, geom.UpTipPeak, bodyCol, frustumThick);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, geom.UpTipPeak, geom.UpTipB, bodyCol, frustumThick);
        DrawLine3D(draw, in viewProj, vpMin, vpSize, geom.UpTipB, geom.UpTipA, bodyCol, frustumThick);
    }

    public static void DrawWireCircle(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        Vec3 center,
        Vec3 axisU,
        Vec3 axisV,
        float radius,
        uint color,
        float thickness = 1.4f,
        int segments = 24)
    {
        if (radius <= 1e-4f || segments < 4)
        {
            return;
        }

        Vec3 prev = center + axisU * radius;
        for (int i = 1; i <= segments; i++)
        {
            float a = (DetMath.TwoPi * i) / segments;
            Vec3 cur = center + (axisU * DetMath.Cos(a) + axisV * DetMath.Sin(a)) * radius;
            DrawLine3D(draw, in viewProj, vpMin, vpSize, prev, cur, color, thickness);
            prev = cur;
        }
    }

    public static void DrawWireSphere(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        Vec3 center,
        float radius,
        uint color,
        float thickness = 1.3f)
    {
        DrawWireCircle(draw, in viewProj, vpMin, vpSize, center, Vec3.UnitX, Vec3.UnitZ, radius, color, thickness);
        DrawWireCircle(draw, in viewProj, vpMin, vpSize, center, Vec3.UnitX, Vec3.UnitY, radius, color, thickness);
        DrawWireCircle(draw, in viewProj, vpMin, vpSize, center, Vec3.UnitY, Vec3.UnitZ, radius, color, thickness);
    }

    public static void DrawCollider(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        in LevelColliderData col,
        bool selected)
    {
        uint color = selected
            ? ImGuiFieldHelpers.PackRgba(255, 224, 70, 240)
            : (col.IsTrigger != 0
                ? ImGuiFieldHelpers.PackRgba(245, 168, 55, 195)
                : ImGuiFieldHelpers.PackRgba(80, 232, 130, 195));
        float thick = selected ? 2.2f : 1.3f;

        switch (col.Kind)
        {
            case LevelColliderKind.Box3D:
                DrawWireBox(draw, in viewProj, vpMin, vpSize, col.Center, col.HalfExtents, Quat.Identity, color, thick);
                break;

            case LevelColliderKind.Sphere3D:
                DrawWireSphere(draw, in viewProj, vpMin, vpSize, col.Center, Math.Max(0.05f, col.Radius), color, thick);
                break;

            case LevelColliderKind.Box2D:
                DrawWireBox(draw, in viewProj, vpMin, vpSize, col.Center, new Vec3(col.HalfExtents.X, col.HalfExtents.Y, 0.05f), Quat.Identity, color, thick);
                break;

            case LevelColliderKind.Circle2D:
                DrawWireCircle(draw, in viewProj, vpMin, vpSize, col.Center, Vec3.UnitX, Vec3.UnitY, Math.Max(0.05f, col.Radius), color, thick);
                break;
        }
    }

    public static void DrawEmitterShape(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        Vec3 origin,
        in VfxPresetData preset)
    {
        uint col = ImGuiFieldHelpers.PackRgba(85, 215, 255, 210);
        switch (preset.Shape)
        {
            case ParticleShape.Point:
                DrawWireSphere(draw, in viewProj, vpMin, vpSize, origin, 0.16f, col, 1.5f);
                break;

            case ParticleShape.Sphere:
                DrawWireSphere(draw, in viewProj, vpMin, vpSize, origin, Math.Max(0.1f, preset.ShapeExtents.X), col, 1.5f);
                break;

            case ParticleShape.Box:
                DrawWireBox(draw, in viewProj, vpMin, vpSize, origin, new Vec3(
                    Math.Max(0.05f, preset.ShapeExtents.X),
                    Math.Max(0.05f, preset.ShapeExtents.Y),
                    Math.Max(0.05f, preset.ShapeExtents.Z)), Quat.Identity, col, 1.5f);
                break;

            case ParticleShape.CircleXZ:
                DrawWireCircle(draw, in viewProj, vpMin, vpSize, origin, Vec3.UnitX, Vec3.UnitZ, Math.Max(0.1f, preset.ShapeExtents.X), col, 1.6f);
                break;

            case ParticleShape.Cone:
            {
                Vec3 dir = preset.BaseDirection.Normalized();
                if (dir.LengthSq() < 1e-6f)
                {
                    dir = Vec3.Up;
                }

                Vec3 u = Vec3.Cross(dir, DetMath.Abs(dir.Y) < 0.9f ? Vec3.Up : Vec3.Right).Normalized();
                Vec3 v = Vec3.Cross(dir, u).Normalized();
                float height = 1.6f;
                float topRadius = Math.Clamp(DetMath.Tan(Math.Min(preset.SpreadAngleRad, 1.35f)) * height, 0.12f, 2.5f);
                float baseRadius = Math.Max(0.05f, preset.ShapeExtents.X * 0.25f);
                Vec3 topCenter = origin + dir * height;

                DrawWireCircle(draw, in viewProj, vpMin, vpSize, origin, u, v, baseRadius, col, 1.4f, 16);
                DrawWireCircle(draw, in viewProj, vpMin, vpSize, topCenter, u, v, topRadius, col, 1.5f, 20);
                DrawLine3D(draw, in viewProj, vpMin, vpSize, origin + u * baseRadius, topCenter + u * topRadius, col, 1.4f);
                DrawLine3D(draw, in viewProj, vpMin, vpSize, origin - u * baseRadius, topCenter - u * topRadius, col, 1.4f);
                DrawLine3D(draw, in viewProj, vpMin, vpSize, origin + v * baseRadius, topCenter + v * topRadius, col, 1.4f);
                DrawLine3D(draw, in viewProj, vpMin, vpSize, origin - v * baseRadius, topCenter - v * topRadius, col, 1.4f);
                break;
            }
        }
    }

    public static void DrawMarkerDiamond(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        Vec3 pos,
        string label,
        bool selected)
    {
        if (!WorldToScreen(pos, in viewProj, vpMin, vpSize, out Vector2 sp, out _))
        {
            return;
        }

        float r = selected ? 9f : 7f;
        uint fill = selected
            ? ImGuiFieldHelpers.PackRgba(255, 210, 64, 235)
            : ImGuiFieldHelpers.PackRgba(210, 115, 255, 215);
        uint border = ImGuiFieldHelpers.PackRgba(16, 18, 24, 240);

        Vector2 top = new Vector2(sp.X, sp.Y - r);
        Vector2 right = new Vector2(sp.X + r, sp.Y);
        Vector2 bot = new Vector2(sp.X, sp.Y + r);
        Vector2 left = new Vector2(sp.X - r, sp.Y);

        draw.AddQuadFilled(top, right, bot, left, fill);
        draw.AddQuad(top, right, bot, left, border, 1.5f);

        if (!string.IsNullOrEmpty(label))
        {
            Vector2 textPos = new Vector2(sp.X + r + 4f, sp.Y - 7f);
            draw.AddText(textPos + new Vector2(1f, 1f), ImGuiFieldHelpers.PackRgba(0, 0, 0, 200), label);
            draw.AddText(textPos, selected ? ImGuiFieldHelpers.PackRgba(255, 240, 150, 255) : ImGuiFieldHelpers.PackRgba(235, 220, 255, 240), label);
        }
    }

    /// <summary>
    /// Draws and processes an interactive 3D Translate / Rotate / Scale gizmo at <paramref name="position"/>.
    /// Returns <c>true</c> if the transform was modified on this frame; sets <paramref name="commitUndo"/> when a drag finishes.
    /// </summary>
    public static bool ManipulateTransform(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vec3 cameraPos,
        Vector2 vpMin,
        Vector2 vpSize,
        bool viewportHovered,
        in GizmoSettings settings,
        ref GizmoDragState drag,
        ref Vec3 position,
        ref Vec3 rotationDeg,
        ref Vec3 scale,
        out bool commitUndo,
        out bool wantsMouse)
    {
        return ManipulateTransform(
            draw,
            in viewProj,
            cameraPos,
            vpMin,
            vpSize,
            viewportHovered,
            in settings,
            ref drag,
            ref position,
            ref rotationDeg,
            ref scale,
            out commitUndo,
            out wantsMouse,
            is2DMode: false,
            orthoHeight: 0f);
    }

    /// <summary>
    /// Draws and processes an interactive 3D or 2D-orthographic Translate / Rotate / Scale gizmo at <paramref name="position"/>.
    /// In 2D mode, exposes X/Y translate + XY plane handle, Z-axis rotate ring, and X/Y scale without a degenerate Z arrow.
    /// </summary>
    public static bool ManipulateTransform(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vec3 cameraPos,
        Vector2 vpMin,
        Vector2 vpSize,
        bool viewportHovered,
        in GizmoSettings settings,
        ref GizmoDragState drag,
        ref Vec3 position,
        ref Vec3 rotationDeg,
        ref Vec3 scale,
        out bool commitUndo,
        out bool wantsMouse,
        bool is2DMode,
        float orthoHeight,
        Quat? gizmoOrientation = null)
    {
        commitUndo = false;
        wantsMouse = drag.IsDragging;

        if (!WorldToScreen(position, in viewProj, vpMin, vpSize, out Vector2 origin2D, out _))
        {
            if (drag.IsDragging && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                drag.IsDragging = false;
                drag.ActiveAxis = -1;
                commitUndo = true;
            }

            return false;
        }

        float safeVpH = Math.Max(1f, vpSize.Y);
        float axisLen;
        if (is2DMode && float.IsFinite(orthoHeight) && orthoHeight > 1e-4f)
        {
            float targetPx = Math.Clamp(safeVpH * 0.14f, 52f, 96f);
            axisLen = (orthoHeight / safeVpH) * targetPx;
        }
        else
        {
            float camDist = Math.Max(0.8f, Vec3.Distance(cameraPos, position));
            axisLen = camDist * 0.18f;
        }

        Vector2 mouse = ImGui.GetMousePos();
        bool lmbDown = ImGui.IsMouseDown(ImGuiMouseButton.Left);
        bool lmbClicked = ImGui.IsMouseClicked(ImGuiMouseButton.Left);
        bool altDown = ImGui.GetIO().KeyAlt;

        Quat orient = gizmoOrientation ?? Quat.Identity;
        float qLenSq = orient.X * orient.X + orient.Y * orient.Y + orient.Z * orient.Z + orient.W * orient.W;
        if (!float.IsFinite(qLenSq) || qLenSq < 1e-6f)
        {
            orient = Quat.Identity;
        }
        else
        {
            orient = orient.Normalized();
        }

        Span<Vec3> axes = stackalloc Vec3[3]
        {
            orient.Rotate(Vec3.UnitX),
            orient.Rotate(Vec3.UnitY),
            orient.Rotate(Vec3.UnitZ),
        };
        Span<uint> baseCols = stackalloc uint[3]
        {
            ImGuiFieldHelpers.PackRgba(238, 72, 72, 245),
            ImGuiFieldHelpers.PackRgba(78, 224, 102, 245),
            ImGuiFieldHelpers.PackRgba(76, 152, 248, 245),
        };
        uint hiCol = ImGuiFieldHelpers.PackRgba(255, 232, 92, 255);

        if (is2DMode)
        {
            return ManipulateTransform2D(
                draw,
                in viewProj,
                vpMin,
                vpSize,
                safeVpH,
                orthoHeight,
                origin2D,
                axisLen,
                mouse,
                lmbDown,
                lmbClicked,
                altDown,
                viewportHovered,
                in settings,
                axes,
                baseCols,
                hiCol,
                ref drag,
                ref position,
                ref rotationDeg,
                ref scale,
                out commitUndo,
                out wantsMouse);
        }

        Span<Vector2> tip2D = stackalloc Vector2[3];
        Span<bool> validAxis = stackalloc bool[3];
        int hoveredAxis = -1;
        float bestDistSq = 12f * 12f;

        for (int a = 0; a < 3; a++)
        {
            validAxis[a] = WorldToScreen(position + axes[a] * axisLen, in viewProj, vpMin, vpSize, out tip2D[a], out _);
            if (validAxis[a] && viewportHovered && !altDown && !drag.IsDragging)
            {
                if ((tip2D[a] - origin2D).Length() < 6f)
                {
                    continue;
                }

                float dSq = PointToSegmentDistanceSq(mouse, origin2D, tip2D[a]);
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    hoveredAxis = a;
                }
            }
        }

        if (hoveredAxis >= 0)
        {
            wantsMouse = true;
        }

        // Draw gizmo visuals
        if (settings.Mode == GizmoMode.Rotate)
        {
            float ringRadius = axisLen * 0.85f;
            for (int a = 0; a < 3; a++)
            {
                bool ringActive = (drag.IsDragging && drag.ActiveAxis == a) || (!drag.IsDragging && hoveredAxis == a);
                uint col = ringActive ? hiCol : baseCols[a];
                float thick = ringActive ? 3.2f : 2.0f;
                Vec3 u = a == 0 ? axes[1] : axes[0];
                Vec3 v = a == 2 ? axes[1] : axes[2];
                DrawWireCircle(draw, in viewProj, vpMin, vpSize, position, u, v, ringRadius, col, thick, 28);
            }
        }

        for (int a = 0; a < 3; a++)
        {
            if (!validAxis[a])
            {
                continue;
            }

            bool active = (drag.IsDragging && drag.ActiveAxis == a) || (!drag.IsDragging && hoveredAxis == a);
            uint col = active ? hiCol : baseCols[a];
            float thick = active ? 3.5f : 2.4f;
            draw.AddLine(origin2D, tip2D[a], col, thick);

            Vector2 dir2D = tip2D[a] - origin2D;
            float len2D = dir2D.Length();
            if (len2D > 4f)
            {
                Vector2 n = dir2D / len2D;
                Vector2 perp = new Vector2(-n.Y, n.X);
                if (settings.Mode == GizmoMode.Scale)
                {
                    draw.AddRectFilled(tip2D[a] - new Vector2(4.5f, 4.5f), tip2D[a] + new Vector2(4.5f, 4.5f), col);
                }
                else
                {
                    Vector2 p0 = tip2D[a] + n * 4f;
                    Vector2 p1 = tip2D[a] - n * 9f + perp * 4.5f;
                    Vector2 p2 = tip2D[a] - n * 9f - perp * 4.5f;
                    draw.AddTriangleFilled(p0, p1, p2, col);
                }
            }
        }

        draw.AddCircleFilled(origin2D, 4.5f, ImGuiFieldHelpers.PackRgba(245, 248, 255, 240), 12);

        // Begin drag on hovered axis
        if (!drag.IsDragging && hoveredAxis >= 0 && lmbClicked && !altDown)
        {
            Vector2 delta2D = tip2D[hoveredAxis] - origin2D;
            float rawLen = delta2D.Length();
            if (rawLen >= 6f)
            {
                drag.IsDragging = true;
                drag.ActiveAxis = hoveredAxis;
                drag.DragStartMouse = mouse;
                drag.StartPosition = position;
                drag.StartRotationDeg = rotationDeg;
                drag.StartScale = scale;
                drag.DragAxisWorld = axes[hoveredAxis];
                drag.ScreenAxisDir = delta2D / rawLen;
                drag.WorldUnitsPerPixel = axisLen / rawLen;
                wantsMouse = true;
                return false;
            }
        }

        // Update active drag
        bool changed = false;
        if (drag.IsDragging)
        {
            wantsMouse = true;
            if (!lmbDown)
            {
                drag.IsDragging = false;
                drag.ActiveAxis = -1;
                commitUndo = true;
                return false;
            }

            Vector2 mouseDelta = mouse - drag.DragStartMouse;
            float projectedPx = Vector2.Dot(mouseDelta, drag.ScreenAxisDir);

            if (settings.Mode == GizmoMode.Translate)
            {
                float worldDelta = projectedPx * drag.WorldUnitsPerPixel;
                if (settings.SnapEnabled)
                {
                    worldDelta = SnapValue(worldDelta, settings.SnapTranslate);
                }

                Vec3 nextPos = drag.StartPosition + drag.DragAxisWorld * worldDelta;
                if (!nextPos.Equals(position))
                {
                    position = nextPos;
                    changed = true;
                }
            }
            else if (settings.Mode == GizmoMode.Rotate)
            {
                float degDelta = (mouseDelta.X - mouseDelta.Y) * 0.45f;
                if (settings.SnapEnabled)
                {
                    degDelta = SnapValue(degDelta, settings.SnapRotateDeg);
                }

                Vec3 nextRot = drag.StartRotationDeg;
                if (drag.ActiveAxis == 0)
                {
                    nextRot.X += degDelta;
                }
                else if (drag.ActiveAxis == 1)
                {
                    nextRot.Y += degDelta;
                }
                else if (drag.ActiveAxis == 2)
                {
                    nextRot.Z += degDelta;
                }

                if (!nextRot.Equals(rotationDeg))
                {
                    rotationDeg = nextRot;
                    changed = true;
                }
            }
            else if (settings.Mode == GizmoMode.Scale)
            {
                float scaleDelta = projectedPx * drag.WorldUnitsPerPixel * 0.65f;
                if (settings.SnapEnabled)
                {
                    scaleDelta = SnapValue(scaleDelta, settings.SnapScale);
                }

                Vec3 nextScale = drag.StartScale;
                if (drag.ActiveAxis == 0)
                {
                    nextScale.X = Math.Max(0.05f, drag.StartScale.X + scaleDelta);
                }
                else if (drag.ActiveAxis == 1)
                {
                    nextScale.Y = Math.Max(0.05f, drag.StartScale.Y + scaleDelta);
                }
                else if (drag.ActiveAxis == 2)
                {
                    nextScale.Z = Math.Max(0.05f, drag.StartScale.Z + scaleDelta);
                }

                if (!nextScale.Equals(scale))
                {
                    scale = nextScale;
                    changed = true;
                }
            }
        }

        return changed;
    }

    private static bool ManipulateTransform2D(
        ImDrawListPtr draw,
        in Mat4 viewProj,
        Vector2 vpMin,
        Vector2 vpSize,
        float safeVpH,
        float orthoHeight,
        Vector2 origin2D,
        float axisLen,
        Vector2 mouse,
        bool lmbDown,
        bool lmbClicked,
        bool altDown,
        bool viewportHovered,
        in GizmoSettings settings,
        ReadOnlySpan<Vec3> axes,
        ReadOnlySpan<uint> baseCols,
        uint hiCol,
        ref GizmoDragState drag,
        ref Vec3 position,
        ref Vec3 rotationDeg,
        ref Vec3 scale,
        out bool commitUndo,
        out bool wantsMouse)
    {
        commitUndo = false;
        wantsMouse = drag.IsDragging;

        Span<Vector2> tip2D = stackalloc Vector2[2];
        Span<bool> validAxis = stackalloc bool[2];
        int hoveredAxis = -1;
        float bestDistSq = 12f * 12f;

        if (settings.Mode == GizmoMode.Translate || settings.Mode == GizmoMode.Scale)
        {
            bool xyValid = false;
            Vector2 xyA = default;
            Vector2 xyB = default;
            Vector2 xyC = default;
            Vector2 xyD = default;

            if (settings.Mode == GizmoMode.Translate)
            {
                float h0 = axisLen * 0.20f;
                float h1 = axisLen * 0.48f;
                xyValid = WorldToScreen(position + axes[0] * h0 + axes[1] * h0, in viewProj, vpMin, vpSize, out xyA, out _) &&
                    WorldToScreen(position + axes[0] * h1 + axes[1] * h0, in viewProj, vpMin, vpSize, out xyB, out _) &&
                    WorldToScreen(position + axes[0] * h1 + axes[1] * h1, in viewProj, vpMin, vpSize, out xyC, out _) &&
                    WorldToScreen(position + axes[0] * h0 + axes[1] * h1, in viewProj, vpMin, vpSize, out xyD, out _);

                if (viewportHovered && !altDown && !drag.IsDragging)
                {
                    bool inQuad = false;
                    if (xyValid)
                    {
                        float minX = MathF.Min(MathF.Min(xyA.X, xyB.X), MathF.Min(xyC.X, xyD.X)) - 3f;
                        float maxX = MathF.Max(MathF.Max(xyA.X, xyB.X), MathF.Max(xyC.X, xyD.X)) + 3f;
                        float minY = MathF.Min(MathF.Min(xyA.Y, xyB.Y), MathF.Min(xyC.Y, xyD.Y)) - 3f;
                        float maxY = MathF.Max(MathF.Max(xyA.Y, xyB.Y), MathF.Max(xyC.Y, xyD.Y)) + 3f;
                        inQuad = mouse.X >= minX && mouse.X <= maxX && mouse.Y >= minY && mouse.Y <= maxY;
                    }

                    bool nearOrigin = Vector2.DistanceSquared(mouse, origin2D) <= 9f * 9f;
                    if (inQuad || nearOrigin)
                    {
                        hoveredAxis = 3;
                    }
                }
            }

            bool testAxes = hoveredAxis < 0 && viewportHovered && !altDown && !drag.IsDragging;
            for (int a = 0; a < 2; a++)
            {
                validAxis[a] = WorldToScreen(position + axes[a] * axisLen, in viewProj, vpMin, vpSize, out tip2D[a], out _);
                if (validAxis[a] && testAxes)
                {
                    if ((tip2D[a] - origin2D).Length() < 6f)
                    {
                        continue;
                    }

                    float dSq = PointToSegmentDistanceSq(mouse, origin2D, tip2D[a]);
                    if (dSq < bestDistSq)
                    {
                        bestDistSq = dSq;
                        hoveredAxis = a;
                    }
                }
            }

            if (settings.Mode == GizmoMode.Translate && xyValid)
            {
                bool xyActive = (drag.IsDragging && drag.ActiveAxis == 3) || (!drag.IsDragging && hoveredAxis == 3);
                uint xyFill = xyActive
                    ? ImGuiFieldHelpers.PackRgba(255, 232, 92, 110)
                    : ImGuiFieldHelpers.PackRgba(86, 198, 245, 70);
                uint xyBorder = xyActive
                    ? hiCol
                    : ImGuiFieldHelpers.PackRgba(106, 212, 255, 220);
                draw.AddQuadFilled(xyA, xyB, xyC, xyD, xyFill);
                draw.AddQuad(xyA, xyB, xyC, xyD, xyBorder, xyActive ? 2.0f : 1.4f);
            }

            for (int a = 0; a < 2; a++)
            {
                if (!validAxis[a])
                {
                    continue;
                }

                bool active = (drag.IsDragging && drag.ActiveAxis == a) || (!drag.IsDragging && hoveredAxis == a);
                uint col = active ? hiCol : baseCols[a];
                float thick = active ? 3.5f : 2.4f;
                draw.AddLine(origin2D, tip2D[a], col, thick);

                Vector2 dir2D = tip2D[a] - origin2D;
                float len2D = dir2D.Length();
                if (len2D > 4f)
                {
                    Vector2 n = dir2D / len2D;
                    Vector2 perp = new Vector2(-n.Y, n.X);
                    if (settings.Mode == GizmoMode.Scale)
                    {
                        draw.AddRectFilled(tip2D[a] - new Vector2(4.5f, 4.5f), tip2D[a] + new Vector2(4.5f, 4.5f), col);
                    }
                    else
                    {
                        Vector2 p0 = tip2D[a] + n * 4f;
                        Vector2 p1 = tip2D[a] - n * 9f + perp * 4.5f;
                        Vector2 p2 = tip2D[a] - n * 9f - perp * 4.5f;
                        draw.AddTriangleFilled(p0, p1, p2, col);
                    }
                }
            }
        }
        else if (settings.Mode == GizmoMode.Rotate)
        {
            float ringRadius = axisLen * 0.85f;
            bool ringValid = WorldToScreen(position + Vec3.UnitX * ringRadius, in viewProj, vpMin, vpSize, out Vector2 ringEdge2D, out _);
            float ringPx = ringValid ? (ringEdge2D - origin2D).Length() : 0f;

            if (ringValid && ringPx >= 8f && viewportHovered && !altDown && !drag.IsDragging)
            {
                float distPx = (mouse - origin2D).Length();
                if (MathF.Abs(distPx - ringPx) <= 12f)
                {
                    hoveredAxis = 2;
                }
            }

            bool zActive = (drag.IsDragging && drag.ActiveAxis == 2) || (!drag.IsDragging && hoveredAxis == 2);
            uint col = zActive ? hiCol : baseCols[2];
            float thick = zActive ? 3.2f : 2.2f;
            DrawWireCircle(draw, in viewProj, vpMin, vpSize, position, Vec3.UnitX, Vec3.UnitY, ringRadius, col, thick, 36);

            if (drag.IsDragging && drag.ActiveAxis == 2 && ringPx >= 8f)
            {
                float angle = Vector2.DistanceSquared(mouse, origin2D) >= 16f
                    ? MathF.Atan2(-(mouse.Y - origin2D.Y), mouse.X - origin2D.X)
                    : drag.StartAngleRad;
                Vector2 spokeTip = origin2D + new Vector2(MathF.Cos(angle) * ringPx, -MathF.Sin(angle) * ringPx);
                draw.AddLine(origin2D, spokeTip, hiCol, 2.0f);
                draw.AddCircleFilled(spokeTip, 4.0f, hiCol, 10);
            }
        }

        draw.AddCircleFilled(origin2D, 4.5f, ImGuiFieldHelpers.PackRgba(245, 248, 255, 240), 12);

        if (hoveredAxis >= 0)
        {
            wantsMouse = true;
        }

        // Begin drag in 2D mode
        if (!drag.IsDragging && hoveredAxis >= 0 && lmbClicked && !altDown)
        {
            float upp = (float.IsFinite(orthoHeight) && orthoHeight > 1e-4f)
                ? (orthoHeight / safeVpH)
                : 0.01f;

            if (hoveredAxis == 3)
            {
                drag.IsDragging = true;
                drag.ActiveAxis = 3;
                drag.DragStartMouse = mouse;
                drag.StartPosition = position;
                drag.StartRotationDeg = rotationDeg;
                drag.StartScale = scale;
                drag.WorldUnitsPerPixel = upp;
                wantsMouse = true;
                return false;
            }

            if (settings.Mode == GizmoMode.Rotate && hoveredAxis == 2)
            {
                drag.IsDragging = true;
                drag.ActiveAxis = 2;
                drag.DragStartMouse = mouse;
                drag.StartPosition = position;
                drag.StartRotationDeg = rotationDeg;
                drag.StartScale = scale;
                drag.StartAngleRad = MathF.Atan2(-(mouse.Y - origin2D.Y), mouse.X - origin2D.X);
                drag.StartAxisParam = 0f;
                drag.WorldUnitsPerPixel = upp;
                wantsMouse = true;
                return false;
            }

            if ((uint)hoveredAxis < 2u)
            {
                Vector2 delta2D = tip2D[hoveredAxis] - origin2D;
                float rawLen = delta2D.Length();
                if (rawLen >= 6f)
                {
                    drag.IsDragging = true;
                    drag.ActiveAxis = hoveredAxis;
                    drag.DragStartMouse = mouse;
                    drag.StartPosition = position;
                    drag.StartRotationDeg = rotationDeg;
                    drag.StartScale = scale;
                    drag.DragAxisWorld = axes[hoveredAxis];
                    drag.ScreenAxisDir = delta2D / rawLen;
                    drag.WorldUnitsPerPixel = axisLen / rawLen;
                    wantsMouse = true;
                    return false;
                }
            }
        }

        // Update active 2D drag
        bool changed = false;
        if (drag.IsDragging)
        {
            wantsMouse = true;
            if (!lmbDown)
            {
                drag.IsDragging = false;
                drag.ActiveAxis = -1;
                commitUndo = true;
                return false;
            }

            Vector2 mouseDelta = mouse - drag.DragStartMouse;

            if (settings.Mode == GizmoMode.Translate)
            {
                if (drag.ActiveAxis == 3)
                {
                    float dx = mouseDelta.X * drag.WorldUnitsPerPixel;
                    float dy = -mouseDelta.Y * drag.WorldUnitsPerPixel;
                    if (settings.SnapEnabled)
                    {
                        dx = SnapValue(dx, settings.SnapTranslate);
                        dy = SnapValue(dy, settings.SnapTranslate);
                    }

                    Vec3 nextPos = new Vec3(drag.StartPosition.X + dx, drag.StartPosition.Y + dy, drag.StartPosition.Z);
                    if (!nextPos.Equals(position))
                    {
                        position = nextPos;
                        changed = true;
                    }
                }
                else if ((uint)drag.ActiveAxis < 2u)
                {
                    float projectedPx = Vector2.Dot(mouseDelta, drag.ScreenAxisDir);
                    float worldDelta = projectedPx * drag.WorldUnitsPerPixel;
                    if (settings.SnapEnabled)
                    {
                        worldDelta = SnapValue(worldDelta, settings.SnapTranslate);
                    }

                    Vec3 nextPos = drag.StartPosition + drag.DragAxisWorld * worldDelta;
                    if (!nextPos.Equals(position))
                    {
                        position = nextPos;
                        changed = true;
                    }
                }
            }
            else if (settings.Mode == GizmoMode.Rotate && drag.ActiveAxis == 2)
            {
                if (Vector2.DistanceSquared(mouse, origin2D) >= 16f)
                {
                    float curAngle = MathF.Atan2(-(mouse.Y - origin2D.Y), mouse.X - origin2D.X);
                    float step = curAngle - drag.StartAngleRad;
                    while (step > DetMath.Pi)
                    {
                        step -= DetMath.TwoPi;
                    }

                    while (step < -DetMath.Pi)
                    {
                        step += DetMath.TwoPi;
                    }

                    drag.StartAxisParam += step;
                    drag.StartAngleRad = curAngle;

                    float degDelta = drag.StartAxisParam * DetMath.Rad2Deg;
                    if (settings.SnapEnabled)
                    {
                        degDelta = SnapValue(degDelta, settings.SnapRotateDeg);
                    }

                    Vec3 nextRot = drag.StartRotationDeg;
                    nextRot.Z += degDelta;
                    if (!nextRot.Equals(rotationDeg))
                    {
                        rotationDeg = nextRot;
                        changed = true;
                    }
                }
            }
            else if (settings.Mode == GizmoMode.Scale && (uint)drag.ActiveAxis < 2u)
            {
                float projectedPx = Vector2.Dot(mouseDelta, drag.ScreenAxisDir);
                float scaleDelta = projectedPx * drag.WorldUnitsPerPixel * 0.65f;
                if (settings.SnapEnabled)
                {
                    scaleDelta = SnapValue(scaleDelta, settings.SnapScale);
                }

                Vec3 nextScale = drag.StartScale;
                if (drag.ActiveAxis == 0)
                {
                    nextScale.X = Math.Max(0.05f, drag.StartScale.X + scaleDelta);
                }
                else if (drag.ActiveAxis == 1)
                {
                    nextScale.Y = Math.Max(0.05f, drag.StartScale.Y + scaleDelta);
                }

                if (!nextScale.Equals(scale))
                {
                    scale = nextScale;
                    changed = true;
                }
            }
        }

        return changed;
    }
}
