using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.PackageLoader;
using UniGetUI.PackageEngine.Tests.Infrastructure.Builders;

namespace UniGetUI.PackageEngine.Tests;

public sealed class UpdateNotificationTrackerTests
{
    private static readonly IPackageManager Alpha = new PackageManagerBuilder().WithName("Alpha").Build();
    private static readonly IPackageManager Beta = new PackageManagerBuilder().WithName("Beta").Build();

    private static IPackage Update(string id, string newVersion, IPackageManager? manager = null) =>
        new PackageBuilder()
            .WithManager(manager ?? Alpha)
            .WithId(id)
            .WithVersion("1.0.0")
            .WithNewVersion(newVersion)
            .Build();

    [Fact]
    public void FirstCheck_AnnouncesEveryUpdate()
    {
        var tracker = new UpdateNotificationTracker();
        IPackage[] updates = [Update("Contoso.A", "2.0.0"), Update("Contoso.B", "3.0.0")];

        Assert.Equal(updates, tracker.MarkAnnounced(updates));
    }

    [Fact]
    public void LaterCheck_AnnouncesOnlyUpdatesNotAnnouncedBefore()
    {
        var tracker = new UpdateNotificationTracker();
        tracker.MarkAnnounced([Update("Contoso.A", "2.0.0"), Update("Contoso.B", "3.0.0")]);

        // A fresh package instance for an already announced update is not new.
        var newOne = Update("Contoso.C", "1.5.0");
        var result = tracker.MarkAnnounced([Update("Contoso.A", "2.0.0"), newOne, Update("Contoso.B", "3.0.0")]);

        Assert.Equal([newOne], result);
    }

    [Fact]
    public void SameSetAgain_AnnouncesNothing()
    {
        var tracker = new UpdateNotificationTracker();
        tracker.MarkAnnounced([Update("Contoso.A", "2.0.0")]);

        Assert.Empty(tracker.MarkAnnounced([Update("Contoso.A", "2.0.0")]));
    }

    [Fact]
    public void NewerVersionOfAnnouncedPackage_IsAnnouncedAgain()
    {
        var tracker = new UpdateNotificationTracker();
        tracker.MarkAnnounced([Update("Contoso.A", "2.0.0")]);

        var newer = Update("Contoso.A", "2.1.0");

        Assert.Equal([newer], tracker.MarkAnnounced([newer]));
    }

    [Fact]
    public void SamePackageIdFromAnotherManager_IsADifferentUpdate()
    {
        var tracker = new UpdateNotificationTracker();
        tracker.MarkAnnounced([Update("Contoso.A", "2.0.0", Alpha)]);

        var fromBeta = Update("Contoso.A", "2.0.0", Beta);

        Assert.Equal([fromBeta], tracker.MarkAnnounced([fromBeta]));
    }

    [Fact]
    public void UpdatesLeftOutOfANotification_AreStillNewLater()
    {
        var tracker = new UpdateNotificationTracker();
        tracker.MarkAnnounced([Update("Contoso.A", "2.0.0")]);

        // Contoso.B was available but not passed (for example, its manager's notifications are off).
        var b = Update("Contoso.B", "3.0.0");

        Assert.Equal([b], tracker.MarkAnnounced([Update("Contoso.A", "2.0.0"), b]));
    }
}
