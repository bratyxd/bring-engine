using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BringEngine.Core.Math;

/// <summary>
/// Deterministic Q16.16 signed fixed-point number.
/// Uses 100% pure integer math for bit-exact cross-platform simulation determinism
/// across x64/ARM64 and Windows/Linux/macOS.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct Fix32 : IEquatable<Fix32>, IComparable<Fix32>
{
    public const int Shift = 16;
    public const int OneRaw = 1 << Shift; // 65536
    public const int HalfRaw = 1 << (Shift - 1);

    public static readonly Fix32 Zero = new Fix32(0);
    public static readonly Fix32 One = new Fix32(OneRaw);
    public static readonly Fix32 Half = new Fix32(HalfRaw);
    public static readonly Fix32 NegOne = new Fix32(-OneRaw);
    public static readonly Fix32 Pi = new Fix32(205887);         // 3.1415863...
    public static readonly Fix32 TwoPi = new Fix32(411775);      // 6.2831878...
    public static readonly Fix32 HalfPi = new Fix32(102944);     // 1.5708007...
    public static readonly Fix32 Deg2Rad = new Fix32(1144);      // 0.017456...
    public static readonly Fix32 Rad2Deg = new Fix32(3754936);   // 57.295776...
    public static readonly Fix32 Epsilon = new Fix32(1);
    public static readonly Fix32 MaxValue = new Fix32(int.MaxValue);
    public static readonly Fix32 MinValue = new Fix32(int.MinValue);

    public readonly int Raw;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Fix32(int raw) => Raw = raw;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix32 FromInt(int v) => new Fix32(v << Shift);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix32 FromFloat(float v)
    {
        if (float.IsNaN(v))
        {
            return Zero;
        }

        if (v >= 32767.9999f)
        {
            return MaxValue;
        }

        if (v <= -32768.0f)
        {
            return MinValue;
        }

        double scaled = System.Math.Round((double)v * OneRaw);
        if (scaled >= int.MaxValue)
        {
            return MaxValue;
        }

        if (scaled <= int.MinValue)
        {
            return MinValue;
        }

        return new Fix32((int)scaled);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix32 FromRatio(int num, int den)
    {
        if (den == 0)
        {
            return num > 0 ? MaxValue : (num < 0 ? MinValue : Zero);
        }

        long q = ((long)num << Shift) / den;
        if (q > int.MaxValue)
        {
            return MaxValue;
        }

        if (q < int.MinValue)
        {
            return MinValue;
        }

        return new Fix32((int)q);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float ToFloat() => Raw * (1.0f / OneRaw);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double ToDouble() => Raw * (1.0 / OneRaw);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ToIntFloor() => Raw >> Shift;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ToIntRound() => (int)(((long)Raw + HalfRaw) >> Shift);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix32 operator +(Fix32 a, Fix32 b) => new Fix32(a.Raw + b.Raw);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix32 operator -(Fix32 a, Fix32 b) => new Fix32(a.Raw - b.Raw);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix32 operator -(Fix32 a) => a.Raw == int.MinValue ? MaxValue : new Fix32(-a.Raw);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix32 operator *(Fix32 a, Fix32 b) => new Fix32((int)(((long)a.Raw * b.Raw) >> Shift));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix32 operator *(Fix32 a, int b) => new Fix32(a.Raw * b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix32 operator *(int a, Fix32 b) => new Fix32(a * b.Raw);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix32 operator /(Fix32 a, Fix32 b)
    {
        if (b.Raw == 0)
        {
            return a.Raw > 0 ? MaxValue : (a.Raw < 0 ? MinValue : Zero);
        }

        long q = ((long)a.Raw << Shift) / b.Raw;
        if (q > int.MaxValue)
        {
            return MaxValue;
        }

        if (q < int.MinValue)
        {
            return MinValue;
        }

        return new Fix32((int)q);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix32 operator /(Fix32 a, int b)
    {
        if (b == 0)
        {
            return a.Raw > 0 ? MaxValue : (a.Raw < 0 ? MinValue : Zero);
        }

        if (a.Raw == int.MinValue && b == -1)
        {
            return MaxValue;
        }

        return new Fix32(a.Raw / b);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator ==(Fix32 a, Fix32 b) => a.Raw == b.Raw;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator !=(Fix32 a, Fix32 b) => a.Raw != b.Raw;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator <(Fix32 a, Fix32 b) => a.Raw < b.Raw;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator >(Fix32 a, Fix32 b) => a.Raw > b.Raw;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator <=(Fix32 a, Fix32 b) => a.Raw <= b.Raw;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator >=(Fix32 a, Fix32 b) => a.Raw >= b.Raw;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix32 Abs(Fix32 a) => a.Raw == int.MinValue ? MaxValue : new Fix32(a.Raw < 0 ? -a.Raw : a.Raw);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix32 Min(Fix32 a, Fix32 b) => a.Raw < b.Raw ? a : b;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix32 Max(Fix32 a, Fix32 b) => a.Raw > b.Raw ? a : b;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix32 Clamp(Fix32 v, Fix32 min, Fix32 max) => v.Raw < min.Raw ? min : (v.Raw > max.Raw ? max : v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix32 Lerp(Fix32 a, Fix32 b, Fix32 t) => a + (b - a) * t;

    /// <summary>
    /// Exact pure-integer square root for Q16.16 fixed-point.
    /// </summary>
    public static Fix32 Sqrt(Fix32 value)
    {
        if (value.Raw <= 0)
        {
            return Zero;
        }

        ulong n = (ulong)(uint)value.Raw << Shift;
        ulong res = 0;
        ulong bit = 1UL << 62;
        while (bit > n)
        {
            bit >>= 2;
        }

        while (bit != 0)
        {
            if (n >= res + bit)
            {
                n -= res + bit;
                res = (res >> 1) + bit;
            }
            else
            {
                res >>= 1;
            }
            bit >>= 2;
        }
        return new Fix32((int)res);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong SqrtU64(ulong n)
    {
        if (n == 0)
        {
            return 0;
        }

        ulong res = 0;
        ulong bit = 1UL << 62;
        while (bit > n)
        {
            bit >>= 2;
        }

        while (bit != 0)
        {
            if (n >= res + bit)
            {
                n -= res + bit;
                res = (res >> 1) + bit;
            }
            else
            {
                res >>= 1;
            }
            bit >>= 2;
        }
        return res;
    }

    /// <summary>
    /// Deterministic pure-integer sine (radian input) via quadrant reduction and minimax polynomial.
    /// Max error &lt; 0.0001 across full domain.
    /// </summary>
    public static Fix32 Sin(Fix32 radians) => SinRaw(radians.Raw);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix32 Cos(Fix32 radians) => SinRaw((long)radians.Raw + HalfPi.Raw);

    private static Fix32 SinRaw(long r)
    {
        long twoPi = TwoPi.Raw;
        long pi = Pi.Raw;
        long halfPi = HalfPi.Raw;

        r %= twoPi;
        if (r > pi)
        {
            r -= twoPi;
        }
        else if (r < -pi)
        {
            r += twoPi;
        }

        bool negate = false;
        if (r < 0)
        {
            negate = true;
            r = -r;
        }
        if (r > halfPi)
        {
            r = pi - r;
        }

        // Normalize x = r / (pi/2) in Q30 [0, 1]
        long x = (r << 30) / halfPi;
        long x2 = (x * x) >> 30;
        long x3 = (x2 * x) >> 30;
        long x5 = (x3 * x2) >> 30;

        // Minimax coefficients for sin(pi/2 * x) in Q30:
        // c1 =  1.5707963268 -> 1686629713
        // c3 = -0.6459640975 -> -693598628
        // c5 =  0.0796926262 ->  85569304
        // c7 = -0.0046817541 ->  -5027000
        long x7 = (x5 * x2) >> 30;
        long y = ((1686629713L * x) >> 30)
               - ((693598628L * x3) >> 30)
               + ((85569304L * x5) >> 30)
               - ((5027000L * x7) >> 30);

        int raw = (int)(y >> 14); // Q30 -> Q16
        if (raw > OneRaw)
        {
            raw = OneRaw;
        }

        if (raw < -OneRaw)
        {
            raw = -OneRaw;
        }

        return new Fix32(negate ? -raw : raw);
    }

    public static Fix32 Atan2(Fix32 y, Fix32 x)
    {
        if (x.Raw == 0)
        {
            if (y.Raw > 0)
            {
                return HalfPi;
            }

            if (y.Raw < 0)
            {
                return -HalfPi;
            }

            return Zero;
        }

        long ay = y.Raw < 0 ? -(long)y.Raw : y.Raw;
        long ax = x.Raw < 0 ? -(long)x.Raw : x.Raw;

        // Rational approximation on [0, 1]: atan(z) ≈ z * (pi/4 + 0.273 * (1 - z))
        bool swap = ay > ax;
        long num = swap ? ax : ay;
        long den = swap ? ay : ax;
        long z = (num << 16) / den; // Q16 in [0, 65536]
        long oneMinusZ = OneRaw - z;
        // pi/4 in Q16 = 51472, 0.273 in Q16 = 17891
        long term = 51472L + ((17891L * oneMinusZ) >> 16);
        long angle = (z * term) >> 16;

        if (swap)
        {
            angle = HalfPi.Raw - angle;
        }

        if (x.Raw < 0)
        {
            angle = Pi.Raw - angle;
        }

        if (y.Raw < 0)
        {
            angle = -angle;
        }

        return new Fix32((int)angle);
    }

    public bool Equals(Fix32 other) => Raw == other.Raw;
    public override bool Equals(object? obj) => obj is Fix32 other && Raw == other.Raw;
    public override int GetHashCode() => Raw;
    public int CompareTo(Fix32 other) => Raw.CompareTo(other.Raw);
    public override string ToString() => ToFloat().ToString("F4");
}

/// <summary>
/// Deterministic Q32.32 signed fixed-point number for high-precision world time,
/// overflow-safe squared distances, and large world coordinates.
/// Uses 100% pure integer math (Int128/UInt128) with zero platform libm calls.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct Fix64 : IEquatable<Fix64>, IComparable<Fix64>
{
    public const int Shift = 32;
    public const long OneRaw = 1L << Shift;
    public const long HalfRaw = 1L << (Shift - 1);

    public static readonly Fix64 Zero = new Fix64(0);
    public static readonly Fix64 One = new Fix64(OneRaw);
    public static readonly Fix64 Half = new Fix64(HalfRaw);
    public static readonly Fix64 NegOne = new Fix64(-OneRaw);
    public static readonly Fix64 Pi = new Fix64(13493037705L);          // 3.1415926536...
    public static readonly Fix64 TwoPi = new Fix64(26986075409L);       // 6.2831853072...
    public static readonly Fix64 HalfPi = new Fix64(6746518852L);       // 1.5707963267...
    public static readonly Fix64 QuarterPi = new Fix64(3373259426L);    // 0.7853981634...
    public static readonly Fix64 Deg2Rad = new Fix64(74961321L);        // 0.0174532925...
    public static readonly Fix64 Rad2Deg = new Fix64(246083499208L);    // 57.295779513...
    public static readonly Fix64 Epsilon = new Fix64(1L);
    public static readonly Fix64 MaxValue = new Fix64(long.MaxValue);
    public static readonly Fix64 MinValue = new Fix64(long.MinValue);

    public readonly long Raw;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Fix64(long raw) => Raw = raw;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix64 FromInt(long v)
    {
        if (v > int.MaxValue)
        {
            return MaxValue;
        }

        if (v < int.MinValue)
        {
            return MinValue;
        }

        return new Fix64(v << Shift);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix64 FromFix32(Fix32 v) => new Fix64((long)v.Raw << 16);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix64 FromFloat(float v) => FromDouble(v);

    /// <summary>
    /// Deterministic pure-integer IEEE-754 double to Q32.32 conversion (zero libm calls, NaN/Inf/overflow safe).
    /// Rounds to nearest even; NaN maps to Zero; ±Inf and out-of-range saturate to MaxValue/MinValue.
    /// </summary>
    public static Fix64 FromDouble(double v)
    {
        ulong bits = BitConverter.DoubleToUInt64Bits(v);
        bool neg = (bits >> 63) != 0;
        int expBits = (int)((bits >> 52) & 0x7FFUL);
        ulong mantissa = bits & 0x000F_FFFF_FFFF_FFFFUL;

        if (expBits == 0x7FF)
        {
            if (mantissa != 0)
            {
                return Zero; // NaN
            }

            return neg ? MinValue : MaxValue; // ±Infinity
        }
        if (expBits == 0)
        {
            return Zero; // ±0 or subnormal (< 2^-1022 << 2^-32)
        }

        ulong sig = (1UL << 52) | mantissa;
        int shift = expBits - 1043; // (expBits - 1023) - 52 + 32

        if (shift >= 11)
        {
            if (shift == 11 && neg && mantissa == 0)
            {
                return MinValue; // Exact -2^31
            }

            return neg ? MinValue : MaxValue;
        }

        if (shift >= 0)
        {
            ulong mag = sig << shift;
            return new Fix64(neg ? -(long)mag : (long)mag);
        }

        int rshift = -shift;
        if (rshift > 53)
        {
            return Zero;
        }

        ulong q = sig >> rshift;
        ulong halfBit = 1UL << (rshift - 1);
        ulong rem = sig & ((1UL << rshift) - 1UL);
        if (rem > halfBit || (rem == halfBit && (q & 1UL) != 0))
        {
            q++;
        }

        return new Fix64(neg ? -(long)q : (long)q);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix64 FromRatio(long num, long den)
    {
        if (den == 0)
        {
            return num > 0 ? MaxValue : (num < 0 ? MinValue : Zero);
        }

        Int128 q = ((Int128)num << Shift) / den;
        if (q > long.MaxValue)
        {
            return MaxValue;
        }

        if (q < long.MinValue)
        {
            return MinValue;
        }

        return new Fix64((long)q);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float ToFloat() => (float)(Raw * (1.0 / OneRaw));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double ToDouble() => Raw * (1.0 / OneRaw);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ToIntFloor() => (int)(Raw >> Shift);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ToIntRound()
    {
        long shifted = (long)(((Int128)Raw + HalfRaw) >> Shift);
        if (shifted > int.MaxValue)
        {
            return int.MaxValue;
        }

        if (shifted < int.MinValue)
        {
            return int.MinValue;
        }

        return (int)shifted;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Fix32 ToFix32()
    {
        long shifted = Raw >> 16;
        if (shifted > int.MaxValue)
        {
            return Fix32.MaxValue;
        }

        if (shifted < int.MinValue)
        {
            return Fix32.MinValue;
        }

        return new Fix32((int)shifted);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix64 operator +(Fix64 a, Fix64 b) => new Fix64(a.Raw + b.Raw);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix64 operator -(Fix64 a, Fix64 b) => new Fix64(a.Raw - b.Raw);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix64 operator -(Fix64 a) => a.Raw == long.MinValue ? MaxValue : new Fix64(-a.Raw);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix64 operator *(Fix64 a, Fix64 b)
    {
        Int128 prod = ((Int128)a.Raw * (Int128)b.Raw) >> Shift;
        if (prod > long.MaxValue)
        {
            return MaxValue;
        }

        if (prod < long.MinValue)
        {
            return MinValue;
        }

        return new Fix64((long)prod);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix64 operator *(Fix64 a, long b)
    {
        Int128 prod = (Int128)a.Raw * b;
        if (prod > long.MaxValue)
        {
            return MaxValue;
        }

        if (prod < long.MinValue)
        {
            return MinValue;
        }

        return new Fix64((long)prod);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix64 operator *(long a, Fix64 b) => b * a;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix64 operator /(Fix64 a, Fix64 b)
    {
        if (b.Raw == 0)
        {
            return a.Raw > 0 ? MaxValue : (a.Raw < 0 ? MinValue : Zero);
        }

        Int128 q = ((Int128)a.Raw << Shift) / b.Raw;
        if (q > long.MaxValue)
        {
            return MaxValue;
        }

        if (q < long.MinValue)
        {
            return MinValue;
        }

        return new Fix64((long)q);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix64 operator /(Fix64 a, long b)
    {
        if (b == 0)
        {
            return a.Raw > 0 ? MaxValue : (a.Raw < 0 ? MinValue : Zero);
        }

        if (a.Raw == long.MinValue && b == -1)
        {
            return MaxValue;
        }

        return new Fix64(a.Raw / b);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator ==(Fix64 a, Fix64 b) => a.Raw == b.Raw;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator !=(Fix64 a, Fix64 b) => a.Raw != b.Raw;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator <(Fix64 a, Fix64 b) => a.Raw < b.Raw;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator >(Fix64 a, Fix64 b) => a.Raw > b.Raw;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator <=(Fix64 a, Fix64 b) => a.Raw <= b.Raw;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator >=(Fix64 a, Fix64 b) => a.Raw >= b.Raw;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix64 Abs(Fix64 a) => a.Raw == long.MinValue ? MaxValue : new Fix64(a.Raw < 0 ? -a.Raw : a.Raw);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix64 Min(Fix64 a, Fix64 b) => a.Raw < b.Raw ? a : b;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix64 Max(Fix64 a, Fix64 b) => a.Raw > b.Raw ? a : b;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix64 Clamp(Fix64 v, Fix64 min, Fix64 max) => v.Raw < min.Raw ? min : (v.Raw > max.Raw ? max : v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix64 Lerp(Fix64 a, Fix64 b, Fix64 t)
    {
        Int128 diff = (Int128)b.Raw - (Int128)a.Raw;
        Int128 res = (Int128)a.Raw + ((diff * (Int128)t.Raw) >> Shift);
        if (res > long.MaxValue)
        {
            return MaxValue;
        }

        if (res < long.MinValue)
        {
            return MinValue;
        }

        return new Fix64((long)res);
    }

    /// <summary>
    /// Exact pure-integer UInt128 square root (returns floor(sqrt(n))).
    /// </summary>
    internal static UInt128 SqrtU128(UInt128 n)
    {
        if (n == 0)
        {
            return 0;
        }

        int msb = 127 - (int)UInt128.LeadingZeroCount(n);
        UInt128 bit = (UInt128)1 << (msb & ~1);
        UInt128 res = 0;
        while (bit != 0)
        {
            UInt128 sum = res + bit;
            if (n >= sum)
            {
                n -= sum;
                res = (res >> 1) + bit;
            }
            else
            {
                res >>= 1;
            }
            bit >>= 2;
        }
        return res;
    }

    /// <summary>
    /// Exact pure-integer square root for Q32.32 fixed-point (error &lt; 1 ULP = 2^-32).
    /// Non-positive inputs return Zero.
    /// </summary>
    public static Fix64 Sqrt(Fix64 value)
    {
        if (value.Raw <= 0)
        {
            return Zero;
        }

        UInt128 n = (UInt128)(ulong)value.Raw << Shift;
        return new Fix64((long)SqrtU128(n));
    }

    /// <summary>
    /// Deterministic pure-integer sine (radian input) via quadrant reduction and Q60 polynomial.
    /// Max error &lt; 1e-8 across full domain; zero platform libm calls.
    /// </summary>
    public static Fix64 Sin(Fix64 radians) => SinRaw(radians.Raw);

    /// <summary>
    /// Deterministic pure-integer cosine (radian input). Zero platform libm calls.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix64 Cos(Fix64 radians) => SinRaw((Int128)radians.Raw + HalfPi.Raw);

    private static Fix64 SinRaw(Int128 r)
    {
        Int128 twoPi = TwoPi.Raw;
        Int128 pi = Pi.Raw;
        Int128 halfPi = HalfPi.Raw;

        r %= twoPi;
        if (r > pi)
        {
            r -= twoPi;
        }
        else if (r < -pi)
        {
            r += twoPi;
        }

        bool negate = false;
        if (r < 0)
        {
            negate = true;
            r = -r;
        }
        if (r > halfPi)
        {
            r = pi - r;
        }

        if (r <= 0)
        {
            return Zero;
        }

        // Normalize x = r / (pi/2) in Q60 [0, 1]
        Int128 x = (r << 60) / halfPi;
        Int128 x2 = (x * x) >> 60;

        // Taylor series of sin((pi/2) * x) in Q60 through x^15 via Horner's method (remainder < 6e-12)
        Int128 poly = -771077950L;                                   // c15
        poly = 65626285697L + ((poly * x2) >> 60);                   // c13
        poly = -4149183757585L + ((poly * x2) >> 60);                // c11
        poly = 184976092165948L + ((poly * x2) >> 60);               // c9
        poly = -5397695021890948L + ((poly * x2) >> 60);             // c7
        poly = 91879342557802000L + ((poly * x2) >> 60);             // c5
        poly = -744745899218905344L + ((poly * x2) >> 60);           // c3
        poly = 1811004864519280640L + ((poly * x2) >> 60);           // c1
        Int128 y = (x * poly) >> 60;

        long raw = (long)((y + (1L << 27)) >> 28); // Q60 -> Q32 rounded
        if (raw > OneRaw)
        {
            raw = OneRaw;
        }

        if (raw < 0)
        {
            raw = 0;
        }

        return new Fix64(negate ? -raw : raw);
    }

    /// <summary>
    /// Deterministic pure-integer two-argument arctangent in radians [-Pi, Pi].
    /// Uses octant reduction + Q60 polynomial (max error &lt; 1e-8); safe for MinValue and (0, 0).
    /// </summary>
    public static Fix64 Atan2(Fix64 y, Fix64 x)
    {
        if (x.Raw == 0)
        {
            if (y.Raw > 0)
            {
                return HalfPi;
            }

            if (y.Raw < 0)
            {
                return -HalfPi;
            }

            return Zero;
        }
        if (y.Raw == 0)
        {
            return x.Raw < 0 ? Pi : Zero;
        }

        Int128 ay = y.Raw < 0 ? -(Int128)y.Raw : (Int128)y.Raw;
        Int128 ax = x.Raw < 0 ? -(Int128)x.Raw : (Int128)x.Raw;

        bool swap = ay > ax;
        Int128 num = swap ? ax : ay;
        Int128 den = swap ? ay : ax;

        const long Q60 = 1L << 60;
        const long TanPi8Q60 = 477555723559750912L;    // (sqrt(2) - 1) * 2^60
        const long QuarterPiQ60 = 905502432259640320L; // (pi / 4) * 2^60

        // z = num / den in Q60, [0, 1] (num <= 2^63 -> num << 60 <= 2^123 < Int128.MaxValue)
        Int128 z = (num << 60) / den;

        bool shifted = z > TanPi8Q60;
        // If z > tan(pi/8), reduce via atan(z) = pi/4 + atan((z - 1) / (z + 1)) so |u| <= sqrt(2) - 1
        Int128 u = shifted ? (((z - Q60) << 60) / (z + Q60)) : z;
        Int128 u2 = (u * u) >> 60;

        // Taylor series of atan(u) in Q60 through u^23 (remainder < 2e-11 for |u| <= 0.4142)
        Int128 poly = -50127021939428128L;                           // -1/23
        poly = 54901024028897472L + ((poly * u2) >> 60);             // +1/21
        poly = -60680079189834048L + ((poly * u2) >> 60);            // -1/19
        poly = 67818912035696880L + ((poly * u2) >> 60);             // +1/17
        poly = -76861433640456464L + ((poly * u2) >> 60);            // -1/15
        poly = 88686269585142080L + ((poly * u2) >> 60);             // +1/13
        poly = -104811045873349728L + ((poly * u2) >> 60);           // -1/11
        poly = 128102389400760768L + ((poly * u2) >> 60);            // +1/9
        poly = -164703072086692416L + ((poly * u2) >> 60);           // -1/7
        poly = 230584300921369408L + ((poly * u2) >> 60);            // +1/5
        poly = -384307168202282304L + ((poly * u2) >> 60);           // -1/3
        poly = Q60 + ((poly * u2) >> 60);                            // +1/1

        Int128 angleQ60 = (u * poly) >> 60;
        if (shifted)
        {
            angleQ60 += QuarterPiQ60;
        }

        if (angleQ60 < 0)
        {
            angleQ60 = 0;
        }

        long angle = (long)((angleQ60 + (1L << 27)) >> 28); // Q60 -> Q32 rounded
        if (swap)
        {
            angle = HalfPi.Raw - angle;
        }

        if (x.Raw < 0)
        {
            angle = Pi.Raw - angle;
        }

        if (y.Raw < 0)
        {
            angle = -angle;
        }

        return new Fix64(angle);
    }

    public bool Equals(Fix64 other) => Raw == other.Raw;
    public override bool Equals(object? obj) => obj is Fix64 other && Raw == other.Raw;
    public override int GetHashCode() => Raw.GetHashCode();
    public int CompareTo(Fix64 other) => Raw.CompareTo(other.Raw);
    public override string ToString() => ToDouble().ToString("F6");
}

[StructLayout(LayoutKind.Sequential)]
public struct FixVec2 : IEquatable<FixVec2>
{
    public Fix32 X, Y;

    public static readonly FixVec2 Zero = new FixVec2(Fix32.Zero, Fix32.Zero);
    public static readonly FixVec2 One = new FixVec2(Fix32.One, Fix32.One);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public FixVec2(Fix32 x, Fix32 y)
    {
        X = x;
        Y = y;
    }

    public static FixVec2 FromFloat(float x, float y) => new FixVec2(Fix32.FromFloat(x), Fix32.FromFloat(y));
    public readonly Vec2 ToVec2() => new Vec2(X.ToFloat(), Y.ToFloat());

    public static FixVec2 operator +(FixVec2 a, FixVec2 b) => new FixVec2(a.X + b.X, a.Y + b.Y);
    public static FixVec2 operator -(FixVec2 a, FixVec2 b) => new FixVec2(a.X - b.X, a.Y - b.Y);
    public static FixVec2 operator *(FixVec2 a, Fix32 s) => new FixVec2(a.X * s, a.Y * s);
    public static Fix32 Dot(FixVec2 a, FixVec2 b) => a.X * b.X + a.Y * b.Y;
    public readonly Fix32 LengthSq() => X * X + Y * Y;

    /// <summary>
    /// Overflow-safe squared length in Q32.32 (Fix64), avoiding Q16.16 overflow beyond ~181 units.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly Fix64 LengthSq64()
    {
        Int128 x = X.Raw;
        Int128 y = Y.Raw;
        Int128 sum = x * x + y * y;
        return new Fix64(sum > long.MaxValue ? long.MaxValue : (long)sum);
    }

    /// <summary>
    /// Overflow-safe squared distance between two FixVec2 points in Q32.32 (Fix64).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix64 DistanceSq64(FixVec2 a, FixVec2 b)
    {
        Int128 dx = (long)a.X.Raw - (long)b.X.Raw;
        Int128 dy = (long)a.Y.Raw - (long)b.Y.Raw;
        Int128 sum = dx * dx + dy * dy;
        return new Fix64(sum > long.MaxValue ? long.MaxValue : (long)sum);
    }

    public readonly Fix32 Length()
    {
        ulong sumSq = (ulong)((long)X.Raw * X.Raw) + (ulong)((long)Y.Raw * Y.Raw);
        ulong lenRaw = Fix32.SqrtU64(sumSq);
        return new Fix32(lenRaw >= int.MaxValue ? int.MaxValue : (int)lenRaw);
    }

    public readonly FixVec2 Normalized()
    {
        ulong sumSq = (ulong)((long)X.Raw * X.Raw) + (ulong)((long)Y.Raw * Y.Raw);
        ulong lenRaw = Fix32.SqrtU64(sumSq);
        if (lenRaw == 0)
        {
            return Zero;
        }

        return new FixVec2(
            new Fix32((int)(((long)X.Raw << Fix32.Shift) / (long)lenRaw)),
            new Fix32((int)(((long)Y.Raw << Fix32.Shift) / (long)lenRaw)));
    }

    public readonly bool Equals(FixVec2 other) => X == other.X && Y == other.Y;
}

[StructLayout(LayoutKind.Sequential)]
public struct FixVec3 : IEquatable<FixVec3>
{
    public Fix32 X, Y, Z;

    public static readonly FixVec3 Zero = new FixVec3(Fix32.Zero, Fix32.Zero, Fix32.Zero);
    public static readonly FixVec3 One = new FixVec3(Fix32.One, Fix32.One, Fix32.One);
    public static readonly FixVec3 UnitX = new FixVec3(Fix32.One, Fix32.Zero, Fix32.Zero);
    public static readonly FixVec3 UnitY = new FixVec3(Fix32.Zero, Fix32.One, Fix32.Zero);
    public static readonly FixVec3 UnitZ = new FixVec3(Fix32.Zero, Fix32.Zero, Fix32.One);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public FixVec3(Fix32 x, Fix32 y, Fix32 z)
    {
        X = x;
        Y = y;
        Z = z;
    }

    public static FixVec3 FromFloat(float x, float y, float z) => new FixVec3(Fix32.FromFloat(x), Fix32.FromFloat(y), Fix32.FromFloat(z));
    public static FixVec3 FromVec3(Vec3 v) => new FixVec3(Fix32.FromFloat(v.X), Fix32.FromFloat(v.Y), Fix32.FromFloat(v.Z));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly Vec3 ToVec3() => new Vec3(X.ToFloat(), Y.ToFloat(), Z.ToFloat());

    public static FixVec3 operator +(FixVec3 a, FixVec3 b) => new FixVec3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static FixVec3 operator -(FixVec3 a, FixVec3 b) => new FixVec3(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static FixVec3 operator -(FixVec3 a) => new FixVec3(-a.X, -a.Y, -a.Z);
    public static FixVec3 operator *(FixVec3 a, Fix32 s) => new FixVec3(a.X * s, a.Y * s, a.Z * s);
    public static FixVec3 operator *(Fix32 s, FixVec3 a) => new FixVec3(a.X * s, a.Y * s, a.Z * s);
    public static FixVec3 operator *(FixVec3 a, int s) => new FixVec3(a.X * s, a.Y * s, a.Z * s);

    public static Fix32 Dot(FixVec3 a, FixVec3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    public static FixVec3 Cross(FixVec3 a, FixVec3 b) => new FixVec3(
        a.Y * b.Z - a.Z * b.Y,
        a.Z * b.X - a.X * b.Z,
        a.X * b.Y - a.Y * b.X);

    public readonly Fix32 LengthSq() => X * X + Y * Y + Z * Z;

    /// <summary>
    /// Overflow-safe squared length in Q32.32 (Fix64), avoiding Q16.16 overflow beyond ~181 units.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly Fix64 LengthSq64()
    {
        Int128 x = X.Raw;
        Int128 y = Y.Raw;
        Int128 z = Z.Raw;
        Int128 sum = x * x + y * y + z * z;
        return new Fix64(sum > long.MaxValue ? long.MaxValue : (long)sum);
    }

    public readonly Fix32 Length()
    {
        ulong sumSq = (ulong)((long)X.Raw * X.Raw) + (ulong)((long)Y.Raw * Y.Raw) + (ulong)((long)Z.Raw * Z.Raw);
        ulong lenRaw = Fix32.SqrtU64(sumSq);
        return new Fix32(lenRaw >= int.MaxValue ? int.MaxValue : (int)lenRaw);
    }

    public static Fix32 DistanceSq(FixVec3 a, FixVec3 b) => (a - b).LengthSq();

    /// <summary>
    /// Overflow-safe squared distance between two FixVec3 points in Q32.32 (Fix64).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Fix64 DistanceSq64(FixVec3 a, FixVec3 b)
    {
        Int128 dx = (long)a.X.Raw - (long)b.X.Raw;
        Int128 dy = (long)a.Y.Raw - (long)b.Y.Raw;
        Int128 dz = (long)a.Z.Raw - (long)b.Z.Raw;
        Int128 sum = dx * dx + dy * dy + dz * dz;
        return new Fix64(sum > long.MaxValue ? long.MaxValue : (long)sum);
    }
    public static Fix32 Distance(FixVec3 a, FixVec3 b) => (a - b).Length();

    public readonly FixVec3 Normalized()
    {
        ulong sumSq = (ulong)((long)X.Raw * X.Raw) + (ulong)((long)Y.Raw * Y.Raw) + (ulong)((long)Z.Raw * Z.Raw);
        ulong lenRaw = Fix32.SqrtU64(sumSq);
        if (lenRaw == 0)
        {
            return Zero;
        }

        return new FixVec3(
            new Fix32((int)(((long)X.Raw << Fix32.Shift) / (long)lenRaw)),
            new Fix32((int)(((long)Y.Raw << Fix32.Shift) / (long)lenRaw)),
            new Fix32((int)(((long)Z.Raw << Fix32.Shift) / (long)lenRaw)));
    }

    public static FixVec3 Lerp(FixVec3 a, FixVec3 b, Fix32 t) => new FixVec3(
        Fix32.Lerp(a.X, b.X, t),
        Fix32.Lerp(a.Y, b.Y, t),
        Fix32.Lerp(a.Z, b.Z, t));

    public readonly bool Equals(FixVec3 other) => X == other.X && Y == other.Y && Z == other.Z;
}

[StructLayout(LayoutKind.Sequential)]
public struct FixQuat : IEquatable<FixQuat>
{
    public Fix32 X, Y, Z, W;

    public static readonly FixQuat Identity = new FixQuat(Fix32.Zero, Fix32.Zero, Fix32.Zero, Fix32.One);

    public FixQuat(Fix32 x, Fix32 y, Fix32 z, Fix32 w)
    {
        X = x;
        Y = y;
        Z = z;
        W = w;
    }

    public static FixQuat FromAxisAngle(FixVec3 axis, Fix32 angleRad)
    {
        FixVec3 n = axis.Normalized();
        if (n.X.Raw == 0 && n.Y.Raw == 0 && n.Z.Raw == 0)
        {
            return Identity;
        }

        Fix32 half = new Fix32(angleRad.Raw >> 1);
        Fix32 s = Fix32.Sin(half);
        Fix32 c = Fix32.Cos(half);
        return new FixQuat(n.X * s, n.Y * s, n.Z * s, c);
    }

    public readonly FixQuat Normalized()
    {
        long x = X.Raw, y = Y.Raw, z = Z.Raw, w = W.Raw;
        ulong ab = (ulong)(x * x) + (ulong)(y * y);
        ulong cd = (ulong)(z * z) + (ulong)(w * w);
        if (ab > ulong.MaxValue - cd)
        {
            x >>= 1;
            y >>= 1;
            z >>= 1;
            w >>= 1;
            ab = (ulong)(x * x) + (ulong)(y * y);
            cd = (ulong)(z * z) + (ulong)(w * w);
        }
        ulong lenRaw = Fix32.SqrtU64(ab + cd);
        if (lenRaw == 0)
        {
            return Identity;
        }

        return new FixQuat(
            new Fix32((int)((x << Fix32.Shift) / (long)lenRaw)),
            new Fix32((int)((y << Fix32.Shift) / (long)lenRaw)),
            new Fix32((int)((z << Fix32.Shift) / (long)lenRaw)),
            new Fix32((int)((w << Fix32.Shift) / (long)lenRaw)));
    }

    public readonly FixVec3 Rotate(FixVec3 v)
    {
        FixVec3 qv = new FixVec3(X, Y, Z);
        FixVec3 t = FixVec3.Cross(qv, v) * 2;
        return v + t * W + FixVec3.Cross(qv, t);
    }

    public readonly Quat ToQuat() => new Quat(X.ToFloat(), Y.ToFloat(), Z.ToFloat(), W.ToFloat());
    public readonly bool Equals(FixQuat other) => X == other.X && Y == other.Y && Z == other.Z && W == other.W;
}
