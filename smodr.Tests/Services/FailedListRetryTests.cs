using smodr.Services;

namespace smodr.Tests.Services;

/// <summary>
///     A directory list that failed reloads when the listener comes back to the window or the network returns, as in
///     shoutkit#328 and shoutkit-android#384, instead of keeping its error until a manual retry.
/// </summary>
[TestClass]
public sealed class FailedListRetryTests
{
    [TestMethod]
    public void ComingBackReloadsWhatFailedOnce()
    {
        var retry = new FailedListRetry();
        var popular = 0;
        var search = 0;
        retry.Failed(DirectoryList.Popular, () => Count(ref popular));
        retry.Failed(DirectoryList.Search, () => Count(ref search));

        Run(retry.Returned());
        Assert.AreEqual(1, popular);
        Assert.AreEqual(1, search);

        // Until a reload fails again, coming back asks nothing.
        Run(retry.Returned());
        Assert.AreEqual(1, popular);
        Assert.AreEqual(1, search);
    }

    [TestMethod]
    public void NothingIsAskedWhenNothingFailed()
    {
        var retry = new FailedListRetry();
        var reloads = 0;
        retry.Failed(DirectoryList.Popular, () => Count(ref reloads));
        retry.Loaded(DirectoryList.Popular);
        Assert.IsEmpty(retry.Returned());
        Assert.IsEmpty(retry.NetworkChanged(false));
        Assert.IsEmpty(retry.NetworkChanged(true));
        Assert.AreEqual(0, reloads);
    }

    [TestMethod]
    public void ALaterFailureReplacesTheEarlierOne()
    {
        var retry = new FailedListRetry();
        var first = 0;
        var second = 0;
        retry.Failed(DirectoryList.Search, () => Count(ref first));
        retry.Failed(DirectoryList.Search, () => Count(ref second));
        Run(retry.Returned());
        Assert.AreEqual(0, first);
        Assert.AreEqual(1, second);
    }

    [TestMethod]
    public void OnlyTheNetworkComingBackReloads()
    {
        var retry = new FailedListRetry();
        var reloads = 0;
        retry.NetworkChanged(false);
        retry.Failed(DirectoryList.Popular, () => Count(ref reloads));

        // Still offline: nothing to gain from asking.
        Run(retry.NetworkChanged(false));
        Assert.AreEqual(0, reloads);

        Run(retry.NetworkChanged(true));
        Assert.AreEqual(1, reloads);

        // Windows repeats the status event while nothing changed; a repeat is not a return.
        retry.Failed(DirectoryList.Popular, () => Count(ref reloads));
        Run(retry.NetworkChanged(true));
        Assert.AreEqual(1, reloads);

        Run(retry.Returned());
        Assert.AreEqual(2, reloads);
    }

    [TestMethod]
    public void AFirstConnectedReportAfterAFailureReloads()
    {
        // The status is not known until Windows first reports it; a list failed meanwhile.
        var retry = new FailedListRetry();
        var reloads = 0;
        retry.Failed(DirectoryList.Search, () => Count(ref reloads));
        Run(retry.NetworkChanged(true));
        Assert.AreEqual(1, reloads);
    }

    private static Task Count(ref int counter)
    {
        counter++;
        return Task.CompletedTask;
    }

    private static void Run(IReadOnlyList<Func<Task>> reloads)
    {
        foreach (var reload in reloads)
        {
            reload().GetAwaiter().GetResult();
        }
    }
}
