namespace Zinwe.Agent.Tray.Tests;

/// <summary>
/// L80(7) · wall-clock limits depend on how busy the PC is, so they run apart, on a quiet PC:
/// <c>$env:ZINWE_TIMING_TESTS = "1"; dotnet test tests\Zinwe.Agent.Tray.Tests --filter Category=Timing</c>.
/// The default run (and build.ps1) skips them; what such a test checks besides the time lives in a default test.
/// </summary>
public static class Timing
{
    public const string Category = "Timing";

    /// <summary>ZINWE_TIMING_TESTS=1 (or the older ZINWE_TIMING_ABSOLUTE=1): the wall-clock limits are held.</summary>
    public static bool On =>
        Environment.GetEnvironmentVariable("ZINWE_TIMING_TESTS") == "1" || Environment.GetEnvironmentVariable("ZINWE_TIMING_ABSOLUTE") == "1";
}

/// <summary>A <see cref="FactAttribute"/> that runs only with <see cref="Timing.On"/>; give the test <c>[Trait("Category", Timing.Category)]</c> too.</summary>
public sealed class TimingFactAttribute : FactAttribute
{
    public TimingFactAttribute()
    {
        if (!Timing.On)
        {
            Skip = "Timing test: run apart on a quiet PC with ZINWE_TIMING_TESTS=1 and --filter Category=Timing (L80).";
        }
    }
}
