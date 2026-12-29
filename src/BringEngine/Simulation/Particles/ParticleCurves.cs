using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BringEngine.Core.Math;

namespace BringEngine.Simulation.Particles;

/// <summary>
/// Interpolation mode for <see cref="FloatCurve8"/>.
/// </summary>
public enum FloatCurveInterpMode : byte
{
    Linear = 0,
    Smooth = 1,
    Step = 2,
}

/// <summary>
/// Single color stop in a <see cref="ColorGradient8"/>.
/// Color RGB channels may exceed 1.0 to drive HDR Bloom.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct ColorGradientStop
{
    public float Time;
    public Vec4 Color;
}

/// <summary>
/// Fixed-capacity unmanaged inline storage for 8 <see cref="ColorGradientStop"/> elements.
/// </summary>
[InlineArray(ColorGradient8.MaxStops)]
public struct ColorGradientStopBuffer8
{
    private ColorGradientStop _element0;
}

/// <summary>
/// Unmanaged 8-stop RGBA color gradient over normalized particle lifetime [0..1].
/// Supports HDR RGB intensities (&gt; 1.0) for Bloom and allocates zero managed memory.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct ColorGradient8
{
    public const int MaxStops = 8;

    public ColorGradientStopBuffer8 Stops;
    public int Count;

    public static ColorGradient8 DefaultTwoStop(Vec4 start, Vec4 end)
    {
        ColorGradient8 gradient = default;
        gradient.Count = 2;
        gradient.Stops[0] = new ColorGradientStop
        {
            Time = 0f,
            Color = SanitizeColor(start),
        };
        gradient.Stops[1] = new ColorGradientStop
        {
            Time = 1f,
            Color = SanitizeColor(end),
        };
        return gradient;
    }

    public static ColorGradient8 DefaultTwoStop(ColorF start, ColorF end)
    {
        return DefaultTwoStop(start.ToVec4(), end.ToVec4());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ColorGradientStop GetStop(int index)
    {
        int clamped = index < 0 ? 0 : (index >= MaxStops ? MaxStops - 1 : index);
        return Unsafe.Add(ref Unsafe.AsRef(in Stops[0]), clamped);
    }

    public void SetStop(int index, float time, Vec4 color)
    {
        if ((uint)index >= (uint)MaxStops)
        {
            return;
        }

        Stops[index] = new ColorGradientStop
        {
            Time = SanitizeTime(time),
            Color = SanitizeColor(color),
        };
        if (index >= Count)
        {
            Count = index + 1;
        }
    }

    public bool TryAddStop(float time, Vec4 color)
    {
        int count = ClampCount(Count);
        if (count >= MaxStops)
        {
            return false;
        }

        Stops[count] = new ColorGradientStop
        {
            Time = SanitizeTime(time),
            Color = SanitizeColor(color),
        };
        Count = count + 1;
        SortByTime();
        return true;
    }

    public bool RemoveStop(int index)
    {
        int count = ClampCount(Count);
        if (index < 0 || index >= count)
        {
            return false;
        }

        for (int i = index; i < count - 1; i++)
        {
            Stops[i] = Stops[i + 1];
        }

        Stops[count - 1] = default;
        Count = count - 1;
        return true;
    }

    public void SortByTime()
    {
        int count = ClampCount(Count);
        Count = count;
        for (int i = 0; i < count; i++)
        {
            ColorGradientStop stop = Stops[i];
            stop.Time = SanitizeTime(stop.Time);
            stop.Color = SanitizeColor(stop.Color);
            Stops[i] = stop;
        }

        for (int i = 1; i < count; i++)
        {
            ColorGradientStop key = Stops[i];
            int j = i - 1;
            while (j >= 0 && Stops[j].Time > key.Time)
            {
                Stops[j + 1] = Stops[j];
                j--;
            }

            Stops[j + 1] = key;
        }
    }

    public readonly Vec4 Evaluate(float t)
    {
        int count = ClampCount(Count);
        if (count <= 0)
        {
            return Vec4.One;
        }

        float clampedT = DetMath.Clamp01(t);
        ref ColorGradientStop firstRef = ref Unsafe.AsRef(in Stops[0]);

        ColorGradientStop first = firstRef;
        if (count == 1 || clampedT <= SanitizeTime(first.Time))
        {
            return SanitizeColor(first.Color);
        }

        ColorGradientStop last = Unsafe.Add(ref firstRef, count - 1);
        if (clampedT >= SanitizeTime(last.Time))
        {
            return SanitizeColor(last.Color);
        }

        for (int i = 0; i < count - 1; i++)
        {
            ColorGradientStop a = Unsafe.Add(ref firstRef, i);
            ColorGradientStop b = Unsafe.Add(ref firstRef, i + 1);
            float tA = SanitizeTime(a.Time);
            float tB = SanitizeTime(b.Time);
            if (clampedT <= tB)
            {
                float span = tB - tA;
                if (span <= 1e-6f)
                {
                    return SanitizeColor(b.Color);
                }

                float u = DetMath.Clamp01((clampedT - tA) / span);
                return Vec4.Lerp(SanitizeColor(a.Color), SanitizeColor(b.Color), u);
            }
        }

        return SanitizeColor(last.Color);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly ColorF EvaluateColorF(float t)
    {
        Vec4 c = Evaluate(t);
        return new ColorF(c.X, c.Y, c.Z, c.W);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ClampCount(int count)
    {
        return count < 0 ? 0 : (count > MaxStops ? MaxStops : count);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SanitizeTime(float time)
    {
        return float.IsFinite(time) ? DetMath.Clamp01(time) : 0f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vec4 SanitizeColor(Vec4 color)
    {
        return new Vec4(
            float.IsFinite(color.X) ? color.X : 0f,
            float.IsFinite(color.Y) ? color.Y : 0f,
            float.IsFinite(color.Z) ? color.Z : 0f,
            float.IsFinite(color.W) ? color.W : 1f);
    }
}

/// <summary>
/// Single keyframe in a <see cref="FloatCurve8"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct FloatCurveKey
{
    public float Time;
    public float Value;
    public float InTangent;
    public float OutTangent;
}

/// <summary>
/// Fixed-capacity unmanaged inline storage for 8 <see cref="FloatCurveKey"/> elements.
/// </summary>
[InlineArray(FloatCurve8.MaxKeys)]
public struct FloatCurveKeyBuffer8
{
    private FloatCurveKey _element0;
}

/// <summary>
/// Unmanaged 8-key float curve over normalized particle lifetime [0..1].
/// Supports Linear, Smooth (cubic Hermite with optional tangents), and Step interpolation with zero GC allocations.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct FloatCurve8
{
    public const int MaxKeys = 8;

    public FloatCurveKeyBuffer8 Keys;
    public int Count;
    public FloatCurveInterpMode InterpMode;
    private byte _pad0;
    private byte _pad1;
    private byte _pad2;

    public static FloatCurve8 DefaultLinear(float a, float b)
    {
        FloatCurve8 curve = default;
        curve.Count = 2;
        curve.InterpMode = FloatCurveInterpMode.Linear;
        curve.Keys[0] = new FloatCurveKey
        {
            Time = 0f,
            Value = SanitizeFloat(a, 1f),
            InTangent = 0f,
            OutTangent = 0f,
        };
        curve.Keys[1] = new FloatCurveKey
        {
            Time = 1f,
            Value = SanitizeFloat(b, 1f),
            InTangent = 0f,
            OutTangent = 0f,
        };
        return curve;
    }

    public static FloatCurve8 DefaultConstant(float value)
    {
        return DefaultLinear(value, value);
    }

    public static FloatCurve8 DefaultSmooth(float a, float b)
    {
        FloatCurve8 curve = DefaultLinear(a, b);
        curve.InterpMode = FloatCurveInterpMode.Smooth;
        return curve;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly FloatCurveKey GetKey(int index)
    {
        int clamped = index < 0 ? 0 : (index >= MaxKeys ? MaxKeys - 1 : index);
        return Unsafe.Add(ref Unsafe.AsRef(in Keys[0]), clamped);
    }

    public void SetKey(int index, float time, float value, float inTangent = 0f, float outTangent = 0f)
    {
        if ((uint)index >= (uint)MaxKeys)
        {
            return;
        }

        Keys[index] = new FloatCurveKey
        {
            Time = SanitizeTime(time),
            Value = SanitizeFloat(value, 0f),
            InTangent = SanitizeFloat(inTangent, 0f),
            OutTangent = SanitizeFloat(outTangent, 0f),
        };
        if (index >= Count)
        {
            Count = index + 1;
        }
    }

    public bool TryAddKey(float time, float value, float inTangent = 0f, float outTangent = 0f)
    {
        int count = ClampCount(Count);
        if (count >= MaxKeys)
        {
            return false;
        }

        Keys[count] = new FloatCurveKey
        {
            Time = SanitizeTime(time),
            Value = SanitizeFloat(value, 0f),
            InTangent = SanitizeFloat(inTangent, 0f),
            OutTangent = SanitizeFloat(outTangent, 0f),
        };
        Count = count + 1;
        SortByTime();
        return true;
    }

    public bool RemoveKey(int index)
    {
        int count = ClampCount(Count);
        if (index < 0 || index >= count)
        {
            return false;
        }

        for (int i = index; i < count - 1; i++)
        {
            Keys[i] = Keys[i + 1];
        }

        Keys[count - 1] = default;
        Count = count - 1;
        return true;
    }

    public void SortByTime()
    {
        int count = ClampCount(Count);
        Count = count;
        for (int i = 0; i < count; i++)
        {
            FloatCurveKey key = Keys[i];
            key.Time = SanitizeTime(key.Time);
            key.Value = SanitizeFloat(key.Value, 0f);
            key.InTangent = SanitizeFloat(key.InTangent, 0f);
            key.OutTangent = SanitizeFloat(key.OutTangent, 0f);
            Keys[i] = key;
        }

        for (int i = 1; i < count; i++)
        {
            FloatCurveKey key = Keys[i];
            int j = i - 1;
            while (j >= 0 && Keys[j].Time > key.Time)
            {
                Keys[j + 1] = Keys[j];
                j--;
            }

            Keys[j + 1] = key;
        }
    }

    public readonly float Evaluate(float t)
    {
        int count = ClampCount(Count);
        if (count <= 0)
        {
            return 1f;
        }

        float clampedT = DetMath.Clamp01(t);
        ref FloatCurveKey firstRef = ref Unsafe.AsRef(in Keys[0]);

        FloatCurveKey first = firstRef;
        if (count == 1 || clampedT <= SanitizeTime(first.Time))
        {
            return SanitizeFloat(first.Value, 1f);
        }

        FloatCurveKey last = Unsafe.Add(ref firstRef, count - 1);
        if (clampedT >= SanitizeTime(last.Time))
        {
            return SanitizeFloat(last.Value, 1f);
        }

        for (int i = 0; i < count - 1; i++)
        {
            FloatCurveKey a = Unsafe.Add(ref firstRef, i);
            FloatCurveKey b = Unsafe.Add(ref firstRef, i + 1);
            float tA = SanitizeTime(a.Time);
            float tB = SanitizeTime(b.Time);
            if (clampedT <= tB)
            {
                float vA = SanitizeFloat(a.Value, 0f);
                float vB = SanitizeFloat(b.Value, 0f);
                float span = tB - tA;
                if (span <= 1e-6f)
                {
                    return vB;
                }

                if (InterpMode == FloatCurveInterpMode.Step)
                {
                    return clampedT < tB ? vA : vB;
                }

                float u = DetMath.Clamp01((clampedT - tA) / span);
                if (InterpMode == FloatCurveInterpMode.Smooth)
                {
                    float u2 = u * u;
                    float u3 = u2 * u;
                    float h00 = 2f * u3 - 3f * u2 + 1f;
                    float h10 = u3 - 2f * u2 + u;
                    float h01 = -2f * u3 + 3f * u2;
                    float h11 = u3 - u2;
                    float m0 = SanitizeFloat(a.OutTangent, 0f) * span;
                    float m1 = SanitizeFloat(b.InTangent, 0f) * span;
                    float res = h00 * vA + h10 * m0 + h01 * vB + h11 * m1;
                    return float.IsFinite(res) ? res : DetMath.Lerp(vA, vB, u);
                }

                return DetMath.Lerp(vA, vB, u);
            }
        }

        return SanitizeFloat(last.Value, 1f);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ClampCount(int count)
    {
        return count < 0 ? 0 : (count > MaxKeys ? MaxKeys : count);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SanitizeTime(float time)
    {
        return float.IsFinite(time) ? DetMath.Clamp01(time) : 0f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SanitizeFloat(float value, float fallback)
    {
        return float.IsFinite(value) ? value : fallback;
    }
}

/// <summary>
/// Scheduled particle burst event evaluated deterministically during <see cref="ParticleSystem.Step"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct ParticleBurstEvent
{
    public const int MaxBursts = 8;

    public float Time;        // Trigger time in seconds relative to active emitter cycle start
    public int Count;         // Particles to spawn per burst trigger
    public int Cycles;        // Number of cycles (0 = infinite while emitter is active, 1 = single burst)
    public float Interval;    // Delay in seconds between repeated cycles
    public float Probability; // Trigger probability in [0..1] rolled deterministically via emitter DetRng

    public static ParticleBurstEvent Create(
        float time,
        int count,
        int cycles = 1,
        float interval = 0f,
        float probability = 1f)
    {
        return new ParticleBurstEvent
        {
            Time = float.IsFinite(time) && time > 0f ? time : 0f,
            Count = count > 0 ? count : 0,
            Cycles = cycles >= 0 ? cycles : 0,
            Interval = float.IsFinite(interval) && interval > 0f ? interval : 0f,
            Probability = float.IsFinite(probability) ? DetMath.Clamp01(probability) : 1f,
        };
    }
}

/// <summary>
/// Fixed-capacity unmanaged inline storage for 8 <see cref="ParticleBurstEvent"/> slots.
/// </summary>
[InlineArray(ParticleBurstEvent.MaxBursts)]
public struct ParticleBurstBuffer8
{
    private ParticleBurstEvent _element0;
}

/// <summary>
/// Fixed-capacity unmanaged inline storage tracking fired burst cycle counts per burst slot.
/// </summary>
[InlineArray(ParticleBurstEvent.MaxBursts)]
public struct ParticleBurstCursorBuffer8
{
    private int _element0;
}
