namespace Starling.Css.Values;

/// <summary>
/// Color space conversion math per CSS Color 4. Implements the linkages
/// sRGB ↔ linear-sRGB ↔ XYZ(D65) ↔ XYZ(D50) ↔ Lab ↔ Lch, and
/// linear-sRGB ↔ Oklab ↔ Oklch. Other RGB spaces (Display P3, A98, Rec2020,
/// ProPhoto) route through XYZ. HSL and HWB route through sRGB.
/// </summary>
public static class ColorConversion
{
    public static (double R, double G, double B) ToSrgb(ColorSpace space, double c1, double c2, double c3)
    {
        var (x, y, z) = ToXyzD65(space, c1, c2, c3);
        return XyzD65ToSrgb(x, y, z);
    }

    public static (double X, double Y, double Z) ToXyzD65(ColorSpace space, double c1, double c2, double c3)
        => space switch
        {
            ColorSpace.Srgb => LinearSrgbToXyzD65(SrgbToLinear(c1), SrgbToLinear(c2), SrgbToLinear(c3)),
            ColorSpace.SrgbLinear => LinearSrgbToXyzD65(c1, c2, c3),
            ColorSpace.DisplayP3 => LinearP3ToXyzD65(SrgbToLinear(c1), SrgbToLinear(c2), SrgbToLinear(c3)),
            ColorSpace.DisplayP3Linear => LinearP3ToXyzD65(c1, c2, c3),
            ColorSpace.A98Rgb => A98RgbToXyzD65(c1, c2, c3),
            ColorSpace.Rec2020 => Rec2020ToXyzD65(c1, c2, c3),
            ColorSpace.ProphotoRgb => ProphotoToXyzD65(c1, c2, c3),
            ColorSpace.XyzD65 => (c1, c2, c3),
            ColorSpace.XyzD50 => XyzD50ToXyzD65(c1, c2, c3),
            ColorSpace.Lab => XyzD50ToXyzD65(LabToXyzD50(c1, c2, c3).X, LabToXyzD50(c1, c2, c3).Y, LabToXyzD50(c1, c2, c3).Z),
            ColorSpace.Lch => XyzD50ToXyzD65(LchToXyzD50(c1, c2, c3).X, LchToXyzD50(c1, c2, c3).Y, LchToXyzD50(c1, c2, c3).Z),
            ColorSpace.Oklab => OklabToXyzD65(c1, c2, c3),
            ColorSpace.Oklch => OklabToXyzD65(c1, c2 * Math.Cos(c3 * Math.PI / 180.0), c2 * Math.Sin(c3 * Math.PI / 180.0)),
            ColorSpace.Hsl => HslToSrgbThenXyz(c1, c2, c3),
            ColorSpace.Hwb => HwbToSrgbThenXyz(c1, c2, c3),
            _ => (0, 0, 0),
        };

    private static (double, double, double) HslToSrgbThenXyz(double h, double s, double l)
    {
        // Relative colors can encode extended sRGB in HSL. Gamut mapping
        // belongs at the output, after any subsequent color conversions.
        var (r, g, b) = ExtendedHslToSrgb(h, s, l);
        return LinearSrgbToXyzD65(SrgbToLinear(r), SrgbToLinear(g), SrgbToLinear(b));
    }

    private static (double, double, double) HwbToSrgbThenXyz(double h, double w, double bk)
    {
        var (r, g, b) = HwbToSrgb(h, w, bk);
        return LinearSrgbToXyzD65(SrgbToLinear(r), SrgbToLinear(g), SrgbToLinear(b));
    }

    public static double SrgbToLinear(double c)
    {
        var abs = Math.Abs(c);
        var sign = c < 0 ? -1.0 : 1.0;
        return abs <= 0.04045 ? c / 12.92 : sign * Math.Pow((abs + 0.055) / 1.055, 2.4);
    }

    public static double LinearToSrgb(double c)
    {
        var abs = Math.Abs(c);
        var sign = c < 0 ? -1.0 : 1.0;
        return abs <= 0.0031308 ? c * 12.92 : sign * (1.055 * Math.Pow(abs, 1.0 / 2.4) - 0.055);
    }

    public static (double X, double Y, double Z) LinearSrgbToXyzD65(double r, double g, double b)
    {
        var x = 0.41239079926595934 * r + 0.357584339383878 * g + 0.1804807884018343 * b;
        var y = 0.21263900587151027 * r + 0.715168678767756 * g + 0.07219231536073371 * b;
        var z = 0.01933081871559182 * r + 0.11919477979462598 * g + 0.9505321522496607 * b;
        return (x, y, z);
    }

    public static (double R, double G, double B) XyzD65ToLinearSrgb(double x, double y, double z)
    {
        var r = 3.2409699419045226 * x - 1.537383177570094 * y - 0.4986107602930034 * z;
        var g = -0.9692436362808796 * x + 1.8759675015077202 * y + 0.04155505740717561 * z;
        var b = 0.05563007969699366 * x - 0.20397695888897652 * y + 1.0569715142428786 * z;
        return (r, g, b);
    }

    public static (double R, double G, double B) XyzD65ToSrgb(double x, double y, double z)
    {
        var (r, g, b) = XyzD65ToLinearSrgb(x, y, z);
        return (LinearToSrgb(r), LinearToSrgb(g), LinearToSrgb(b));
    }

    private static (double, double, double) LinearP3ToXyzD65(double lr, double lg, double lb)
    {
        var x = 0.4865709486482162 * lr + 0.26566769316909306 * lg + 0.1982172852343625 * lb;
        var y = 0.2289745640697488 * lr + 0.6917385218365064 * lg + 0.079286914093745 * lb;
        var z = 0.0 * lr + 0.04511338185890264 * lg + 1.043944368900976 * lb;
        return (x, y, z);
    }

    internal static (double, double, double) XyzD65ToWideRgb(ColorSpace space, double x, double y, double z)
    {
        if (space == ColorSpace.ProphotoRgb)
        {
            (x, y, z) = XyzD65ToXyzD50(x, y, z);
        }
#if STARLING_BLOOD_ENGINE
        int operation = space switch
        {
            ColorSpace.DisplayP3 => 10,
            ColorSpace.DisplayP3Linear => 11,
            ColorSpace.A98Rgb => 12,
            ColorSpace.Rec2020 => 13,
            ColorSpace.ProphotoRgb => 14,
            _ => throw new ArgumentOutOfRangeException(nameof(space)),
        };
        Span<double> components = stackalloc double[] { x, y, z };
        if (Starling.Codecs.BloodNative.TryColorMix(components, operation))
        {
            return (components[0], components[1], components[2]);
        }
#endif

        static double Encode(double value, double power) => Math.CopySign(Math.Pow(Math.Abs(value), power), value);
        static double Prophoto(double value) => Math.Abs(value) <= 1d / 512 ? value * 16 : Encode(value, 1 / 1.8);
        switch (space)
        {
            case ColorSpace.DisplayP3:
            case ColorSpace.DisplayP3Linear:
                double r = 2.493496911941425 * x - 0.9313836179191237 * y - 0.4027107844507168 * z;
                double g = -0.8294889695615747 * x + 1.7626640603183459 * y + 0.023624685841943584 * z;
                double b = 0.03584583024378436 * x - 0.07617238926804176 * y + 0.9568845240076871 * z;
                return space == ColorSpace.DisplayP3Linear ? (r, g, b) : (LinearToSrgb(r), LinearToSrgb(g), LinearToSrgb(b));
            case ColorSpace.A98Rgb:
                return (
                    Encode(2.041587903810746 * x - 0.5650069742788596 * y - 0.3447313507783295 * z, 256d / 563),
                    Encode(-0.9692436362808793 * x + 1.87596750150772 * y + 0.04155505740717549 * z, 256d / 563),
                    Encode(0.013444280632031182 * x - 0.11836239223101833 * y + 1.0151749943912052 * z, 256d / 563));
            case ColorSpace.Rec2020:
                return (
                    Encode(1.7166511879713195 * x - 0.3556707837765167 * y - 0.2533662813709288 * z, 1 / 2.4),
                    Encode(-0.6666843518325094 * x + 1.616481236634988 * y + 0.015768545812847874 * z, 1 / 2.4),
                    Encode(0.017639857445311966 * x - 0.042770613257811195 * y + 0.9421031212355321 * z, 1 / 2.4));
            case ColorSpace.ProphotoRgb:
                return (
                    Prophoto(1.3457868816471585 * x - 0.25557208737979464 * y - 0.051101864975545266 * z),
                    Prophoto(-0.544630705124902 * x + 1.508247742845147 * y + 0.020527447436421407 * z),
                    Prophoto(1.2119675456389454 * z));
            default: throw new ArgumentOutOfRangeException(nameof(space));
        }
    }

    private static (double, double, double) A98RgbToXyzD65(double r, double g, double b)
    {
        // gamma 2.19921875
        double Lin(double v) => Math.Sign(v) * Math.Pow(Math.Abs(v), 563.0 / 256.0);
        var lr = Lin(r); var lg = Lin(g); var lb = Lin(b);
        var x = 0.5766690429101305 * lr + 0.1855582379065463 * lg + 0.1882286462349947 * lb;
        var y = 0.297344975250536 * lr + 0.6273635662554661 * lg + 0.0752914584939979 * lb;
        var z = 0.0270313613864123 * lr + 0.0706888525358272 * lg + 0.9913375368376388 * lb;
        return (x, y, z);
    }

    private static (double, double, double) Rec2020ToXyzD65(double r, double g, double b)
    {
        // CSS Color 4 §10.8 uses the BT.1886 display curve, extended by sign outside the gamut.
        static double Linearize(double channel) => Math.CopySign(Math.Pow(Math.Abs(channel), 2.4), channel);

        var lr = Linearize(r);
        var lg = Linearize(g);
        var lb = Linearize(b);
        var x = 0.6369580483012911 * lr + 0.14461690358620838 * lg + 0.16888097516247837 * lb;
        var y = 0.26270021201126703 * lr + 0.6779980715188708 * lg + 0.05930171646986196 * lb;
        var z = 0.0 * lr + 0.028072693049087428 * lg + 1.0609850577107572 * lb;
        return (x, y, z);
    }

    private static (double, double, double) ProphotoToXyzD65(double r, double g, double b)
    {
        double Lin(double v)
        {
            var abs = Math.Abs(v);
            var sign = v < 0 ? -1.0 : 1.0;
            return abs <= 16.0 / 512.0 ? v / 16.0 : sign * Math.Pow(abs, 1.8);
        }
        var lr = Lin(r); var lg = Lin(g); var lb = Lin(b);
        // ProPhoto is D50; convert to D65 via Bradford
        var x50 = 0.7977666449006423 * lr + 0.13518129740053308 * lg + 0.0313477341283922 * lb;
        var y50 = 0.2880748288194013 * lr + 0.711835234241873 * lg + 0.00008993693872564 * lb;
        var z50 = 0.0 * lr + 0.0 * lg + 0.8251046025104602 * lb;
        return XyzD50ToXyzD65(x50, y50, z50);
    }

    // Bradford D50 -> D65
    public static (double X, double Y, double Z) XyzD50ToXyzD65(double x, double y, double z)
    {
        var nx = 0.955473421488075 * x - 0.02309845494876471 * y + 0.06325924320057072 * z;
        var ny = -0.0283697093338637 * x + 1.0099953980813041 * y + 0.021041441191917323 * z;
        var nz = 0.012314014864481998 * x - 0.020507649298898964 * y + 1.330365926242124 * z;
        return (nx, ny, nz);
    }

    public static (double X, double Y, double Z) XyzD65ToXyzD50(double x, double y, double z)
    {
        var nx = 1.0479297925449969 * x + 0.022946870601609652 * y - 0.05019226628920524 * z;
        var ny = 0.02962780877005599 * x + 0.9904344267538799 * y - 0.017073799063418826 * z;
        var nz = -0.009243040646204504 * x + 0.015055191490298152 * y + 0.7518742814281371 * z;
        return (nx, ny, nz);
    }

    public static (double X, double Y, double Z) LabToXyzD50(double L, double a, double b)
    {
        const double kappa = 24389.0 / 27.0;
        const double epsilon = 216.0 / 24389.0;
        // Use the same D50 chromaticity as the Bradford adaptation.
        const double Xn = 0.3457 / 0.3585, Yn = 1.0, Zn = 0.2958 / 0.3585;
        var fy = (L + 16.0) / 116.0;
        var fx = a / 500.0 + fy;
        var fz = fy - b / 200.0;
        double FInv(double f) => Math.Pow(f, 3) > epsilon ? Math.Pow(f, 3) : (116.0 * f - 16.0) / kappa;
        var xr = FInv(fx);
        var yr = L > kappa * epsilon ? Math.Pow(fy, 3) : L / kappa;
        var zr = FInv(fz);
        return (xr * Xn, yr * Yn, zr * Zn);
    }

    public static (double L, double a, double b) XyzD50ToLab(double x, double y, double z)
    {
        const double kappa = 24389.0 / 27.0;
        const double epsilon = 216.0 / 24389.0;
        const double Xn = 0.3457 / 0.3585, Yn = 1.0, Zn = 0.2958 / 0.3585;
        var xr = x / Xn; var yr = y / Yn; var zr = z / Zn;
        double F(double t) => t > epsilon ? Math.Cbrt(t) : (kappa * t + 16.0) / 116.0;
        var fx = F(xr); var fy = F(yr); var fz = F(zr);
        return (116.0 * fy - 16.0, 500.0 * (fx - fy), 200.0 * (fy - fz));
    }

    public static (double X, double Y, double Z) LchToXyzD50(double L, double c, double h)
    {
        var rad = h * Math.PI / 180.0;
        var a = c * Math.Cos(rad);
        var b = c * Math.Sin(rad);
        return LabToXyzD50(L, a, b);
    }

    public static (double X, double Y, double Z) OklabToXyzD65(double L, double a, double b)
    {
        // Invert the same XYZ and LMS matrices as XyzD65ToOklab.
        // A mismatch introduces chroma into neutral colors.
        var l_ = L + 0.3963377773761749 * a + 0.2158037573099136 * b;
        var m_ = L - 0.1055613458156586 * a - 0.0638541728258133 * b;
        var s_ = L - 0.0894841775298119 * a - 1.2914855480194092 * b;
        var l = l_ * l_ * l_;
        var m = m_ * m_ * m_;
        var s = s_ * s_ * s_;
        // LMS → XYZ D65
        var x = 1.2268798758459243 * l - 0.5578149944602171 * m + 0.2813910456659647 * s;
        var y = -0.0405757452148008 * l + 1.112286803280317 * m - 0.0717110580655164 * s;
        var z = -0.0763729366746601 * l - 0.4214933324022432 * m + 1.5869240198367816 * s;
        return (x, y, z);
    }

    public static (double L, double a, double b) XyzD65ToOklab(double x, double y, double z)
    {
        var l = 0.819022437996703 * x + 0.3619062600528904 * y - 0.1288737815209879 * z;
        var m = 0.0329836539323885 * x + 0.9292868615863434 * y + 0.0361446663506424 * z;
        var s = 0.0481771893596242 * x + 0.2642395317527308 * y + 0.6335478284694309 * z;
        var l_ = Math.Cbrt(l); var m_ = Math.Cbrt(m); var s_ = Math.Cbrt(s);
        return (
            0.210454268309314 * l_ + 0.7936177747023054 * m_ - 0.0040720430116193 * s_,
            1.9779985324311684 * l_ - 2.42859224204858 * m_ + 0.450593709617411 * s_,
            0.0259040424655478 * l_ + 0.7827717124575296 * m_ - 0.8086757549230774 * s_);
    }

    /// <summary>HSL with h in degrees, s/l in 0..1 → sRGB 0..1.</summary>
    public static (double R, double G, double B) HslToSrgb(double h, double s, double l)
        => ExtendedHslToSrgb(h, Math.Clamp(s, 0, 1), Math.Clamp(l, 0, 1));

    internal static (double R, double G, double B) ExtendedHslToSrgb(double h, double s, double l)
    {
        h = ((h % 360.0) + 360.0) % 360.0;
        double F(double n)
        {
            var k = (n + h / 30.0) % 12.0;
            var a = s * Math.Min(l, 1 - l);
            return l - a * Math.Max(-1.0, Math.Min(Math.Min(k - 3.0, 9.0 - k), 1.0));
        }
        return (F(0), F(8), F(4));
    }

    /// <summary>HWB with h in degrees, w/b in 0..1 → sRGB 0..1.</summary>
    public static (double R, double G, double B) HwbToSrgb(double h, double w, double black)
    {
        if (w + black >= 1)
        {
            var gray = w / (w + black);
            return (gray, gray, gray);
        }
        var (r, g, b) = HslToSrgb(h, 1.0, 0.5);
        // Interpolate between the endpoints directly. Subtracting
        // whiteness and then adding it back can round a half-byte down.
        r = (1 - r) * w + r * (1 - black);
        g = (1 - g) * w + g * (1 - black);
        b = (1 - b) * w + b * (1 - black);
        return (r, g, b);
    }

    public static (double H, double S, double L) SrgbToHsl(double r, double g, double b)
    {
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var l = (max + min) / 2.0;
        var d = max - min;
        if (d == 0)
        {
            return (0, 0, l);
        }

        var s = l is 0 or 1 ? 0 : (max - l) / Math.Min(l, 1 - l);
        double h;
        if (max == r)
        {
            h = (g - b) / d + (g < b ? 6.0 : 0.0);
        }
        else if (max == g)
        {
            h = (b - r) / d + 2.0;
        }
        else
        {
            h = (r - g) / d + 4.0;
        }

        return s < 0 ? ((h * 60.0 + 180) % 360, -s, l) : (h * 60.0, s, l);
    }
}
