using System.Runtime.InteropServices;
using Xunit;

namespace DebugAgent.Tests;

// CI runs this suite on more than one runtime (.NET 8, the oldest the README supports, and the newest runtime
// on the runner). The job names the runtime it expects through DEBUG_AGENT_EXPECT_RUNTIME_MAJOR; the test
// then fails if the test host was rolled forward to another runtime, which is the only proof that "the suite
// passed on .NET 8" is about .NET 8 and not about a newer runtime the test app rolled forward to.
public class RuntimeVersionTests
{
    [Fact]
    public void the_suite_runs_on_the_runtime_ci_expects()
    {
        var expected = Environment.GetEnvironmentVariable("DEBUG_AGENT_EXPECT_RUNTIME_MAJOR");
        var actual = Environment.Version.Major;
        var output = $"runtime: {RuntimeInformation.FrameworkDescription} ({Environment.Version})";
        if (string.IsNullOrEmpty(expected))
        {
            Assert.True(actual >= 8, output);
            return;
        }
        Assert.True(int.TryParse(expected, out var major), $"DEBUG_AGENT_EXPECT_RUNTIME_MAJOR is not a number: {expected}");
        Assert.True(actual == major, $"{output}; expected .NET {major} (DEBUG_AGENT_EXPECT_RUNTIME_MAJOR)");
    }
}
