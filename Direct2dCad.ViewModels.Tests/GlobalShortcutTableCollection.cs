using System.Reflection;
using Xunit.v3;

[assembly: Direct2dCad.ViewModels.Tests.CountRunningTests]

namespace Direct2dCad.ViewModels.Tests;

/// <summary>
/// Tests that change the process-wide <c>CadShortcuts</c> table away from its defaults. Every MainViewModel
/// (MainWindowTestContext builds one) applies the saved shortcuts to that table, so another test starting a
/// workspace could reset it between such a test's write and its check. xUnit runs this collection with no other
/// test in parallel. Every other test only writes or reads the defaults, so it may keep running in parallel.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GlobalShortcutTableCollection
{
    public const string Name = "Global shortcut table";

    /// <summary>Fails when the calling test is not the only one running, so a missing collection shows up at once.</summary>
    public static void AssertNoOtherTestIsRunning()
    {
        var others = CountRunningTestsAttribute.Running - 1;
        Assert.True(others == 0, $"{others} other test(s) run while this test changes the global shortcut table.");
    }
}

/// <summary>Counts the tests of this assembly that are running right now.</summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class CountRunningTestsAttribute : BeforeAfterTestAttribute
{
    private static int _running;

    public static int Running => Volatile.Read(ref _running);

    public override void Before(MethodInfo methodUnderTest, IXunitTest test) => Interlocked.Increment(ref _running);

    public override void After(MethodInfo methodUnderTest, IXunitTest test) => Interlocked.Decrement(ref _running);
}
