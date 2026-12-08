namespace FishZeta.Views;

/// <summary>
/// Closed-form damped harmonic oscillator solver for interruptible, velocity-preserving UI springs.
/// Unconditionally stable for arbitrary frame deltas.
/// </summary>
public static class SpringSolver
{
    public const double DefaultPositionTolerance = 0.25;
    public const double DefaultVelocityTolerance = 4.0;

    /// <summary>
    /// Advances a 1D spring by <paramref name="dtSeconds"/> toward <paramref name="target"/>.
    /// Returns <c>true</c> when the spring has settled and snapped to <paramref name="target"/>.
    /// </summary>
    public static bool Step(
        ref double value,
        ref double velocity,
        double target,
        double dtSeconds,
        double stiffness = 260.0,
        double dampingRatio = 1.0,
        double positionTolerance = DefaultPositionTolerance,
        double velocityTolerance = DefaultVelocityTolerance)
    {
        var dt = Math.Clamp(dtSeconds, 0.0005, 0.05);
        var x0 = value - target;
        var v0 = velocity;

        if (Math.Abs(x0) <= positionTolerance && Math.Abs(v0) <= velocityTolerance)
        {
            value = target;
            velocity = 0.0;
            return true;
        }

        var omega0 = Math.Sqrt(Math.Max(1.0, stiffness));
        var zeta = Math.Max(0.05, dampingRatio);

        double x;
        double v;

        if (Math.Abs(zeta - 1.0) < 1e-4)
        {
            // Critically damped
            var exp = Math.Exp(-omega0 * dt);
            var c = v0 + omega0 * x0;
            x = exp * (x0 + c * dt);
            v = exp * (v0 - c * omega0 * dt);
        }
        else if (zeta < 1.0)
        {
            // Underdamped (gentle bounce)
            var omegaD = omega0 * Math.Sqrt(1.0 - zeta * zeta);
            var exp = Math.Exp(-zeta * omega0 * dt);
            var cos = Math.Cos(omegaD * dt);
            var sin = Math.Sin(omegaD * dt);
            var a = x0;
            var b = (v0 + zeta * omega0 * x0) / omegaD;
            x = exp * (a * cos + b * sin);
            v = exp * ((-zeta * omega0 * a + omegaD * b) * cos + (-zeta * omega0 * b - omegaD * a) * sin);
        }
        else
        {
            // Overdamped
            var gamma = omega0 * Math.Sqrt(zeta * zeta - 1.0);
            var r1 = -zeta * omega0 + gamma;
            var r2 = -zeta * omega0 - gamma;
            var c1 = (v0 - r2 * x0) / (2.0 * gamma);
            var c2 = x0 - c1;
            var e1 = Math.Exp(r1 * dt);
            var e2 = Math.Exp(r2 * dt);
            x = c1 * e1 + c2 * e2;
            v = c1 * r1 * e1 + c2 * r2 * e2;
        }

        if (Math.Abs(x) <= positionTolerance && Math.Abs(v) <= velocityTolerance)
        {
            value = target;
            velocity = 0.0;
            return true;
        }

        value = target + x;
        velocity = v;
        return false;
    }
}

/// <summary>
/// Reference-counted coordinator that tracks active high-priority UI motion
/// (window drag, resize, roll-up springs, smooth scrolling) so background UI work
/// such as icon batch updates can pause until motion settles.
/// </summary>
public static class MotionHoldCoordinator
{
    private static int _activeHolds;

    public static bool IsAnyMotionActive => Volatile.Read(ref _activeHolds) > 0;
    public static int ActiveHoldCount => Volatile.Read(ref _activeHolds);

    public static event Action? MotionSettled;

    public static IDisposable BeginHold()
    {
        Interlocked.Increment(ref _activeHolds);
        return new HoldToken();
    }

    internal static void ResetForTests()
    {
        Volatile.Write(ref _activeHolds, 0);
    }

    private static void ReleaseHold()
    {
        var remaining = Interlocked.Decrement(ref _activeHolds);
        if (remaining < 0)
        {
            Interlocked.Exchange(ref _activeHolds, 0);
            return;
        }

        if (remaining == 0)
            MotionSettled?.Invoke();
    }

    private sealed class HoldToken : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                ReleaseHold();
        }
    }
}
