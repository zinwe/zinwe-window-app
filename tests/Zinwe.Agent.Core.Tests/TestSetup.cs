using System.Runtime.CompilerServices;
using Zinwe.Agent.Core.Chat;

namespace Zinwe.Agent.Core.Tests;

/// <summary>Runs once when the test assembly loads, before any test.</summary>
internal static class TestSetup
{
    /// <summary>
    /// The Drive upload tests PUT to a local fake of Google (<c>http://127.0.0.1:9100/upload/drive/…</c>). Only tests turn
    /// that on; the service never does, so a release build PUTs to Google's upload path and nowhere else.
    /// </summary>
#pragma warning disable CA2255 // a test assembly's own set-up: exactly what a module initializer is for
    [ModuleInitializer]
    internal static void AllowTheLocalGoogleFake() => DriveSession.AllowLoopbackForTests = true;
#pragma warning restore CA2255
}
