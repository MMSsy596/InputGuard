namespace InputGuard.Core.Productivity;

/// <summary>
/// Unconditionally stable damped harmonic spring integrator modeled after Apple CASpringAnimation.
/// Uses sub-stepped semi-implicit Euler integration with dt clamping so sleep/resume or frame hitches
/// can never cause oscillation blow-up or NaN values.
/// </summary>
public struct SpringValue
{
    private const double RestPositionEpsilon = 0.12;
    private const double RestVelocityEpsilon = 0.45;
    private const double MaxFrameDeltaSeconds = 0.050;
    private const double SubStepSeconds = 0.008;

    public double Position { get; private set; }
    public double Velocity { get; private set; }
    public double Target { get; private set; }
    public double Stiffness { get; }
    public double Damping { get; }

    public SpringValue(double initialValue, double stiffness = 390.0, double damping = 27.0)
    {
        Position = initialValue;
        Velocity = 0.0;
        Target = initialValue;
        Stiffness = Math.Max(10.0, stiffness);
        Damping = Math.Max(1.0, damping);
    }

    public readonly bool IsAtRest =>
        Math.Abs(Target - Position) <= RestPositionEpsilon
        && Math.Abs(Velocity) <= RestVelocityEpsilon;

    public void SetTarget(double target)
    {
        if (double.IsNaN(target) || double.IsInfinity(target))
        {
            return;
        }

        Target = target;
    }

    public void SnapTo(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return;
        }

        Position = value;
        Target = value;
        Velocity = 0.0;
    }

    public void AddImpulse(double velocityDelta)
    {
        if (double.IsNaN(velocityDelta) || double.IsInfinity(velocityDelta))
        {
            return;
        }

        Velocity = Math.Clamp(Velocity + velocityDelta, -4500.0, 4500.0);
    }

    /// <summary>
    /// Advances the spring by dtSeconds. Returns true if still moving, false if settled at Target.
    /// </summary>
    public bool Step(double dtSeconds)
    {
        if (dtSeconds <= 0 || double.IsNaN(dtSeconds) || double.IsInfinity(dtSeconds))
        {
            return !IsAtRest;
        }

        double remaining = Math.Min(dtSeconds, MaxFrameDeltaSeconds);
        while (remaining > 1e-6)
        {
            double h = Math.Min(remaining, SubStepSeconds);
            double displacement = Position - Target;
            double accel = (-Stiffness * displacement) - (Damping * Velocity);

            Velocity += accel * h;
            Position += Velocity * h;
            remaining -= h;
        }

        if (IsAtRest)
        {
            Position = Target;
            Velocity = 0.0;
            return false;
        }

        return true;
    }
}

/// <summary>
/// Extracts a vibrant, high-contrast RGB accent color from BGRA32 album-art thumbnails
/// for Dynamic Island waveform bars and ambient glow.
/// </summary>
public static class MediaColorExtractor
{
    public static (byte R, byte G, byte B) ExtractVibrantAccent(ReadOnlySpan<byte> bgraBytes)
    {
        // Default signature cyan (#38BDF8) when no chromatic pixels exist
        const byte defaultR = 0x38, defaultG = 0xBD, defaultB = 0xF8;

        if (bgraBytes.Length < 4)
        {
            return (defaultR, defaultG, defaultB);
        }

        long sumR = 0, sumG = 0, sumB = 0, totalWeight = 0;
        int pixelCount = bgraBytes.Length / 4;
        int strideStep = Math.Max(1, pixelCount / 512); // Sample up to ~512 pixels (<0.03ms)

        for (int idx = 0; idx < pixelCount; idx += strideStep)
        {
            int offset = idx * 4;
            byte b = bgraBytes[offset];
            byte g = bgraBytes[offset + 1];
            byte r = bgraBytes[offset + 2];
            byte a = bgraBytes[offset + 3];

            if (a < 128) continue;

            byte max = Math.Max(r, Math.Max(g, b));
            byte min = Math.Min(r, Math.Min(g, b));
            int chroma = max - min;

            // Ignore near-black, washed-out white, and dull gray pixels
            if (max < 38 || min > 232 || chroma < 24)
            {
                continue;
            }

            int weight = chroma;
            sumR += r * weight;
            sumG += g * weight;
            sumB += b * weight;
            totalWeight += weight;
        }

        if (totalWeight == 0)
        {
            return (defaultR, defaultG, defaultB);
        }

        double avgR = (double)sumR / totalWeight;
        double avgG = (double)sumG / totalWeight;
        double avgB = (double)sumB / totalWeight;

        // Boost luminance/vibrance so waveform & rim glow stay bright against dark obsidian glass
        double peak = Math.Max(avgR, Math.Max(avgG, avgB));
        if (peak > 1.0 && peak < 215.0)
        {
            double boost = 225.0 / peak;
            avgR = Math.Min(255.0, avgR * boost);
            avgG = Math.Min(255.0, avgG * boost);
            avgB = Math.Min(255.0, avgB * boost);
        }

        return ((byte)Math.Round(avgR), (byte)Math.Round(avgG), (byte)Math.Round(avgB));
    }
}
