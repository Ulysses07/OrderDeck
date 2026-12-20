using System.Linq;
using FluentAssertions;
using OrderDeck.App.ViewModels;
using Xunit;

namespace OrderDeck.Tests.App;

public class MainShellChatFilterTests
{
    private static int VisibleCount(MainShellViewModel vm) =>
        vm.ChatView.Cast<ChatMessageViewModel>().Count();

    [Fact]
    public void No_filter_shows_every_message()
    {
        using var h = MainShellTestHarness.Build();
        h.Vm.ChatMessages.Add(MainShellTestHarness.ChatVm("ayse", "A100 alıyorum"));
        h.Vm.ChatMessages.Add(MainShellTestHarness.ChatVm("fatma", "merhaba"));

        VisibleCount(h.Vm).Should().Be(2);
    }

    [Fact]
    public void Search_matches_username_and_text_case_insensitively()
    {
        using var h = MainShellTestHarness.Build();
        h.Vm.ChatMessages.Add(MainShellTestHarness.ChatVm("ayse", "merhaba"));
        h.Vm.ChatMessages.Add(MainShellTestHarness.ChatVm("fatma", "AYSE'ye selam"));
        h.Vm.ChatMessages.Add(MainShellTestHarness.ChatVm("zeynep", "başka"));

        h.Vm.ChatSearchText = "ayse";

        // Kullanıcı adı ya da metin — operatör hangisini hatırlarsa.
        VisibleCount(h.Vm).Should().Be(2);
    }

    private static ChatMessageViewModel Chat(string platform, string username, string? displayName, string text) => new(
        new OrderDeck.Core.Chat.ChatMessage(Guid.NewGuid().ToString("N"), platform, null, username, displayName, null,
            text, 1000, Array.Empty<string>()), isSenderBlacklisted: false);

    [Theory]
    [InlineData("ornekkanal")]
    [InlineData("@ornekkanal")]
    [InlineData("ORNEK")]
    [InlineData("@ornek")]
    public void Search_finds_a_youtube_sender_by_the_handle_shown_on_the_row(string query)
    {
        // YouTube'da kullanıcı adı kanal kimliğidir; operatör satırda handle'ı görür ve onu arar.
        using var h = MainShellTestHarness.Build();
        var channelId = "UC" + Guid.NewGuid().ToString("N")[..22];
        h.Vm.ChatMessages.Add(Chat("youtube", channelId, "@ornekkanal", "merhaba"));
        h.Vm.ChatMessages.Add(Chat("youtube", "UC" + Guid.NewGuid().ToString("N")[..22], "@baskakanal", "selam"));

        h.Vm.ChatSearchText = query;

        h.Vm.ChatView.Cast<ChatMessageViewModel>().Should().ContainSingle()
            .Which.Username.Should().Be(channelId);
    }

    [Fact]
    public void Search_on_other_platforms_is_unchanged_username_and_text_only()
    {
        // Öbür platformlar değişmez: arama eskisi gibi yalnız kullanıcı adına ve metne bakar; görünen ad
        // aranmaz, baştaki "@" kırpılmaz. Kanal kimliğiyle kayıtlı olmayan YouTube satırı da böyledir.
        using var h = MainShellTestHarness.Build();
        h.Vm.ChatMessages.Add(Chat("instagram", "ornek.hesap", "Görünen Ad", "merhaba"));
        h.Vm.ChatMessages.Add(Chat("youtube", "ornekkanal", "Başka Görünen", "selam"));
        h.Vm.ChatMessages.Add(MainShellTestHarness.ChatVm("ayse", "e-posta: a@b"));

        h.Vm.ChatSearchText = "görünen";
        VisibleCount(h.Vm).Should().Be(0);

        h.Vm.ChatSearchText = "@ayse";
        VisibleCount(h.Vm).Should().Be(0);

        h.Vm.ChatSearchText = "ornek";
        VisibleCount(h.Vm).Should().Be(2);

        h.Vm.ChatSearchText = "@";
        VisibleCount(h.Vm).Should().Be(1, "yalnız metninde \"@\" geçen satır");
    }

    [Fact]
    public void Search_with_only_an_at_sign_does_not_match_every_youtube_handle()
    {
        using var h = MainShellTestHarness.Build();
        h.Vm.ChatMessages.Add(Chat("youtube", "UC" + Guid.NewGuid().ToString("N")[..22], "@ornekkanal", "merhaba"));

        h.Vm.ChatSearchText = "@";

        VisibleCount(h.Vm).Should().Be(0);
    }

    [Fact]
    public void Only_active_code_filters_by_the_hero_code()
    {
        using var h = MainShellTestHarness.Build();
        h.Vm.ChatMessages.Add(MainShellTestHarness.ChatVm("ayse", "a100 alıyorum"));
        h.Vm.ChatMessages.Add(MainShellTestHarness.ChatVm("fatma", "B200 alıyorum"));
        h.Vm.ActiveCode = "A100";

        h.Vm.OnlyActiveCode = true;

        VisibleCount(h.Vm).Should().Be(1);
    }

    [Fact]
    public void Only_active_code_is_inert_while_no_code_is_active()
    {
        using var h = MainShellTestHarness.Build();
        h.Vm.ChatMessages.Add(MainShellTestHarness.ChatVm("ayse", "a100"));
        h.Vm.ChatMessages.Add(MainShellTestHarness.ChatVm("fatma", "B200"));
        h.Vm.ActiveCode = "";

        h.Vm.OnlyActiveCode = true;

        // Kod yokken her şeyi gizlemek sohbeti boşaltır ve operatör paneli
        // bozuldu sanır — filtre kendini devre dışı bırakır.
        VisibleCount(h.Vm).Should().Be(2);
    }

    [Fact]
    public void Filters_combine()
    {
        using var h = MainShellTestHarness.Build();
        h.Vm.ChatMessages.Add(MainShellTestHarness.ChatVm("ayse", "A100 alıyorum"));
        h.Vm.ChatMessages.Add(MainShellTestHarness.ChatVm("fatma", "A100 alıyorum"));
        h.Vm.ActiveCode = "A100";

        h.Vm.OnlyActiveCode = true;
        h.Vm.ChatSearchText = "fatma";

        VisibleCount(h.Vm).Should().Be(1);
    }

    [Fact]
    public void Changing_the_active_code_refreshes_the_view()
    {
        using var h = MainShellTestHarness.Build();
        h.Vm.ChatMessages.Add(MainShellTestHarness.ChatVm("ayse", "A100"));
        h.Vm.ChatMessages.Add(MainShellTestHarness.ChatVm("fatma", "B200"));
        h.Vm.ActiveCode = "A100";
        h.Vm.OnlyActiveCode = true;

        h.Vm.ActiveCode = "B200";

        // Filtre delegesi ActiveCode'u okuyor ama CollectionView bunu
        // kendiliğinden bilmez — Refresh() tetiklenmeli.
        VisibleCount(h.Vm).Should().Be(1);
        h.Vm.ChatView.Cast<ChatMessageViewModel>().Single().Username.Should().Be("fatma");
    }
}
