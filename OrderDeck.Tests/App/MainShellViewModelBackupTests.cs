using System.Linq;
using FluentAssertions;
using OrderDeck.App.ViewModels;
using OrderDeck.Core.Chat;
using Xunit;

namespace OrderDeck.Tests.App;

/// <summary>
/// Tests for the backup-buyer flow on <see cref="MainShellViewModel"/> —
/// chip on every queued label, "begin backup mode → pick chat user → label
/// joins the queue as tentative" path, and the cancellation routes that
/// keep the queue + counts consistent.
///
/// All tests run against an in-memory SQLite + a started session; uses
/// <see cref="MainShellTestHarness"/> to skip the WPF / license boilerplate.
/// </summary>
public class MainShellViewModelBackupTests
{
    [Fact]
    public void Begin_backup_mode_sets_target_label_and_banner()
    {
        using var h = MainShellTestHarness.Build();
        MainShellTestHarness.EnqueueLabel(h.Vm, "@buyer", 199m);
        var label = h.Vm.PrintQueue[0];

        h.Vm.BeginAddBackupCommand.Execute(label);

        h.Vm.IsInBackupSelectionMode.Should().BeTrue();
        h.Vm.BackupTargetLabel.Should().Be(label);
        h.Vm.BackupModeBanner.Should().NotBeNull();
        h.Vm.BackupModeBanner!.Should().Contain("@buyer");
    }

    [Fact]
    public void Cancel_backup_selection_clears_state()
    {
        using var h = MainShellTestHarness.Build();
        MainShellTestHarness.EnqueueLabel(h.Vm, "@buyer", 199m);
        var label = h.Vm.PrintQueue[0];

        h.Vm.BeginAddBackupCommand.Execute(label);
        h.Vm.CancelBackupSelectionCommand.Execute(null);

        h.Vm.IsInBackupSelectionMode.Should().BeFalse();
        h.Vm.BackupTargetLabel.Should().BeNull();
        h.Vm.BackupModeBanner.Should().BeNull();
    }

    [Fact]
    public void TryAssignChatAsBackup_outside_mode_returns_false()
    {
        using var h = MainShellTestHarness.Build();
        MainShellTestHarness.EnqueueLabel(h.Vm, "@buyer", 199m);

        var consumed = h.Vm.TryAssignChatAsBackup(MainShellTestHarness.ChatVm("@yedek", "ben de"));

        consumed.Should().BeFalse(
            "no backup target set → caller falls through to the normal queue flow");
        h.Vm.PrintQueue.Should().HaveCount(1, "no new label was added");
    }

    [Fact]
    public void TryAssignChatAsBackup_in_mode_creates_tentative_label_and_clears_mode()
    {
        using var h = MainShellTestHarness.Build();
        MainShellTestHarness.EnqueueLabel(h.Vm, "@buyer", 199m);
        var parentVm = h.Vm.PrintQueue[0];
        h.Vm.BeginAddBackupCommand.Execute(parentVm);

        var consumed = h.Vm.TryAssignChatAsBackup(MainShellTestHarness.ChatVm("@yedek", "ben de aldım"));

        consumed.Should().BeTrue();
        h.Vm.IsInBackupSelectionMode.Should().BeFalse("backup-mode auto-clears after assignment");
        h.Vm.PrintQueue.Should().HaveCount(2, "the tentative backup is now queued alongside the parent");

        var backupVm = h.Vm.PrintQueue.Single(l => l.Label.IsTentativeBackup);
        backupVm.Label.ParentLabelId.Should().Be(parentVm.Id);
        backupVm.Label.Price.Should().Be(parentVm.Price, "default mirrors the parent's price");
        backupVm.Label.IsBackupPromoted.Should().BeTrue("Y stamp prints on the spare sticker");
    }

    [Fact]
    public void Adding_backup_increments_parent_chip_count_in_place()
    {
        // The chip on the parent row should reflect backup count without a
        // full queue requery — we assert the in-place bump that
        // TryAssignChatAsBackup does on the LabelViewModel.
        using var h = MainShellTestHarness.Build();
        MainShellTestHarness.EnqueueLabel(h.Vm, "@buyer", 199m);
        var parentVm = h.Vm.PrintQueue[0];
        h.Vm.BeginAddBackupCommand.Execute(parentVm);

        parentVm.BackupCount.Should().Be(0);
        h.Vm.TryAssignChatAsBackup(MainShellTestHarness.ChatVm("@yedek1", "ben de"));

        parentVm.BackupCount.Should().Be(1);
    }

    [Fact]
    public void Begin_backup_mode_with_null_parent_is_a_noop()
    {
        // Defensive: the chip click can theoretically fire with no item if
        // a stale binding catches it — should silently ignore, not throw.
        using var h = MainShellTestHarness.Build();

        h.Vm.BeginAddBackupCommand.Execute(null);

        h.Vm.IsInBackupSelectionMode.Should().BeFalse();
    }

    [Fact]
    public void Tentative_backup_in_queue_has_parent_pointer_and_zero_chip_count()
    {
        // The tentative-backup row gets its own LabelViewModel; its own
        // BackupCount stays at 0 (it's a leaf, not a parent).
        using var h = MainShellTestHarness.Build();
        MainShellTestHarness.EnqueueLabel(h.Vm, "@buyer", 199m);
        h.Vm.BeginAddBackupCommand.Execute(h.Vm.PrintQueue[0]);
        h.Vm.TryAssignChatAsBackup(MainShellTestHarness.ChatVm("@yedek", "+1"));

        var backup = h.Vm.PrintQueue.Single(l => l.Label.IsTentativeBackup);
        backup.BackupCount.Should().Be(0);
        backup.Label.ParentLabelId.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void Multiple_backups_for_same_parent_create_distinct_queue_rows()
    {
        using var h = MainShellTestHarness.Build();
        MainShellTestHarness.EnqueueLabel(h.Vm, "@buyer", 199m);
        var parent = h.Vm.PrintQueue[0];

        h.Vm.BeginAddBackupCommand.Execute(parent);
        h.Vm.TryAssignChatAsBackup(MainShellTestHarness.ChatVm("@yedek1", "+1"));

        h.Vm.BeginAddBackupCommand.Execute(parent);
        h.Vm.TryAssignChatAsBackup(MainShellTestHarness.ChatVm("@yedek2", "+1"));

        h.Vm.BeginAddBackupCommand.Execute(parent);
        h.Vm.TryAssignChatAsBackup(MainShellTestHarness.ChatVm("@yedek3", "+1"));

        h.Vm.PrintQueue.Should().HaveCount(4, "1 parent + 3 tentative backups");
        parent.BackupCount.Should().Be(3);
        h.Vm.PrintQueue.Where(l => l.Label.IsTentativeBackup).Should().HaveCount(3);
    }

    [Fact]
    public void Tentative_backup_persists_via_label_service()
    {
        // Round-trips through the persistence layer — a second call to
        // GetBackups (the Service equivalent of what the cancel flow does)
        // should see the tentative row.
        using var h = MainShellTestHarness.Build();
        MainShellTestHarness.EnqueueLabel(h.Vm, "@buyer", 199m);
        var parent = h.Vm.PrintQueue[0];
        h.Vm.BeginAddBackupCommand.Execute(parent);
        h.Vm.TryAssignChatAsBackup(MainShellTestHarness.ChatVm("@yedek", "+1"));

        var backups = h.Labels.GetBackups(parent.Id);

        backups.Should().HaveCount(1);
        backups[0].Username.Should().Be("@yedek");
        backups[0].IsTentativeBackup.Should().BeTrue();
    }

    private static ChatMessageViewModel Chat(string platform, string username, string? displayName) => new(
        new ChatMessage(Guid.NewGuid().ToString("N"), platform, null, username, displayName, null,
            $"ben de {Guid.NewGuid():N}", 1000, Array.Empty<string>()), isSenderBlacklisted: false);

    private static ChatMessageViewModel NamelessChat(string platform, string username) => Chat(platform, username, null);

    /// <summary><see cref="MainShellTestHarness.EnqueueLabel"/>'in verilen sohbet satırıyla hâli: çekmece servisi
    /// verilmemiş harness'te ekleme baştan sona senkron koşar, köprü güvenlidir.</summary>
    private static void Enqueue(MainShellViewModel vm, ChatMessageViewModel chat)
    {
        vm.ActivePriceText = "199";
        vm.AddChatToQueueAsync(chat).GetAwaiter().GetResult();
    }

    [Fact]
    public void Backup_mode_banner_names_a_youtube_label_by_its_handle_not_the_channel_id()
    {
        using var h = MainShellTestHarness.Build();
        var channelId = "UC" + new string('x', 18) + "Zq_7";
        Enqueue(h.Vm, Chat("youtube", channelId, "@ornekkanal"));
        var label = h.Vm.PrintQueue[0];

        h.Vm.BeginAddBackupCommand.Execute(label);

        h.Vm.BackupModeBanner.Should().Contain("'@ornekkanal'").And.NotContain(channelId);
    }

    [Fact]
    public void Backup_mode_banner_still_names_a_label_on_another_platform_by_its_raw_username()
    {
        // Öbür platformlar değişmez: görünen ad kullanıcı adından farklı olsa da şerit eskisi gibi kullanıcı adını yazar.
        using var h = MainShellTestHarness.Build();
        Enqueue(h.Vm, Chat("instagram", "ornek.hesap", "Görünen Ad"));
        var label = h.Vm.PrintQueue[0];

        h.Vm.BeginAddBackupCommand.Execute(label);

        h.Vm.BackupModeBanner.Should().Be("Yedek modu: 'ornek.hesap' etiketi için chat'ten birini seç (ESC iptal)");
    }

    [Fact]
    public void Backup_of_a_nameless_youtube_sender_never_stores_the_channel_id_as_display_name()
    {
        // Görünen ad yedeğin etiketine VERİ olarak yazılır. Kanal kimliği oraya kopyalansaydı
        // gösterim kuralı onu gerçek ad sanıp kuyruğa ve kâğıda basardı.
        using var h = MainShellTestHarness.Build();
        MainShellTestHarness.EnqueueLabel(h.Vm, "@buyer", 199m);
        h.Vm.BeginAddBackupCommand.Execute(h.Vm.PrintQueue[0]);
        var channelId = "UC" + new string('x', 18) + "Zq_7";

        h.Vm.TryAssignChatAsBackup(NamelessChat("youtube", channelId)).Should().BeTrue();

        var backup = h.Vm.PrintQueue.Single(l => l.Label.IsTentativeBackup);
        backup.Label.Username.Should().Be(channelId, "kimlik değişmez");
        backup.Label.DisplayName.Should().BeNullOrEmpty();
        backup.Display.Should().Be("YouTube …Zq_7");
    }

    [Fact]
    public void Backup_of_a_nameless_sender_on_another_platform_still_copies_the_username()
    {
        using var h = MainShellTestHarness.Build();
        MainShellTestHarness.EnqueueLabel(h.Vm, "@buyer", 199m);
        h.Vm.BeginAddBackupCommand.Execute(h.Vm.PrintQueue[0]);

        h.Vm.TryAssignChatAsBackup(NamelessChat("tiktok", "yedek.hesap")).Should().BeTrue();

        var backup = h.Vm.PrintQueue.Single(l => l.Label.IsTentativeBackup);
        backup.Label.DisplayName.Should().Be("yedek.hesap");
        backup.Display.Should().Be("yedek.hesap");
    }
}
