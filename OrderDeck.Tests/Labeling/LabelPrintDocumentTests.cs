using FluentAssertions;
using OrderDeck.Core.Sales;
using OrderDeck.Core.Settings;
using OrderDeck.Labeling;
using Xunit;

namespace OrderDeck.Tests.Labeling;

public class LabelPrintDocumentTests
{
    [Fact]
    public void MmToHundredths_converts_60mm_to_correct_imaging_units()
    {
        // PrintDocument page units are 1/100 inch. 1 inch = 25.4 mm.
        // 60mm = 60 / 25.4 inch = ~2.362 inch = ~236 hundredths.
        var hundredths = LabelPrintDocument.MmToHundredths(60);
        hundredths.Should().BeInRange(235, 237);
    }

    [Fact]
    public void MmToHundredths_converts_30mm_correctly()
    {
        var hundredths = LabelPrintDocument.MmToHundredths(30);
        hundredths.Should().BeInRange(117, 119);
    }

    [Theory]
    [InlineData("instagram", "IG")]
    [InlineData("tiktok",    "TT")]
    [InlineData("facebook",  "FB")]
    [InlineData("youtube",   "YT")]
    [InlineData("Instagram", "IG")] // case-insensitive
    [InlineData("",          "??")]
    [InlineData("unknown",   "??")]
    public void PlatformAbbreviation_returns_two_letter_code(string platform, string expected)
    {
        LabelPrintDocument.PlatformAbbreviation(platform).Should().Be(expected);
    }

    [Fact]
    public void BuildLines_splits_username_and_message_with_price()
    {
        var lines = LabelPrintDocument.BuildLines("@ayse_y", "MAVI XL aldım", price: 100m);

        lines.Should().HaveCount(2);
        lines[0].Text.Should().Be("@ayse_y");
        lines[0].IsBold.Should().BeTrue();

        lines[1].Text.Should().Contain("MAVI XL aldım");
        lines[1].Text.Should().Contain("100");
    }

    [Fact]
    public void BuildLines_formats_decimal_price_without_trailing_zeros()
    {
        var lines = LabelPrintDocument.BuildLines("@a", "x", 100m);
        lines[1].Text.Should().Contain("100");
        lines[1].Text.Should().NotContain("100.00");
    }

    [Fact]
    public void BuildLines_keeps_decimal_when_meaningful()
    {
        var lines = LabelPrintDocument.BuildLines("@a", "x", 99.50m);
        lines[1].Text.Should().Contain("99.5").And.Contain("TL");
    }

    [Fact]
    public void BuildLines_gift_mode_shows_keyword_and_HEDIYE_not_price()
    {
        // Çekiliş kazanan etiketi: ad + çekiliş kodu (keyword) + "HEDİYE", fiyat YOK.
        var lines = LabelPrintDocument.BuildLines("Örnek Müşteri", "KAZAN", price: 0m, isGift: true);

        lines.Should().HaveCount(2);
        lines[0].Text.Should().Be("Örnek Müşteri");
        lines[1].Text.Should().Contain("KAZAN").And.Contain("HEDİYE");
        lines[1].Text.Should().NotContain("TL");
    }

    // ── ResolveDisplayLabel: YouTube channel ID fix ──────────────────────

    private static Label MakeLabel(string username, string? displayName) =>
        new(
            Id: "L1", SessionId: "S1", CustomerId: "C1",
            Platform: "youtube", Username: username,
            MessageText: "msg", Code: null, Price: 100m,
            AddedAt: 1000L, PrintedAt: null,
            DisplayName: displayName);

    // ── BuildFittedSecondLine: uzun mesajda fiyat ASLA kesilmez ──────────
    // Gerçek Graphics ile ölçer; sonuç verilen genişlikte kalır, fiyat tam.

    [Fact]
    public void BuildFittedSecondLine_long_message_truncates_but_keeps_price()
    {
        using var bmp = new System.Drawing.Bitmap(10, 10);
        using var g = System.Drawing.Graphics.FromImage(bmp);
        using var font = new System.Drawing.Font("Arial", 12f);
        const float maxWidth = 150f;
        var longMsg = "çok uzun bir aldım mesajı kırmızı kazak XL beden acele lütfen";

        var line = LabelPrintDocument.BuildFittedSecondLine(g, longMsg, 250m, isGift: false, font, maxWidth);

        line.Should().EndWith("250 TL");                 // fiyat kesilmedi
        line.Should().Contain("…");                       // mesaj kısaldı
        g.MeasureString(line, font).Width.Should().BeLessThanOrEqualTo(maxWidth + 8f);
    }

    [Fact]
    public void BuildFittedSecondLine_short_message_kept_whole_with_price()
    {
        using var bmp = new System.Drawing.Bitmap(10, 10);
        using var g = System.Drawing.Graphics.FromImage(bmp);
        using var font = new System.Drawing.Font("Arial", 12f);

        var line = LabelPrintDocument.BuildFittedSecondLine(g, "kısa", 100m, isGift: false, font, 600f);

        line.Should().Be("kısa  100 TL");
        line.Should().NotContain("…");
    }

    [Fact]
    public void BuildFittedSecondLine_gift_mode_ends_with_HEDIYE_no_TL()
    {
        using var bmp = new System.Drawing.Bitmap(10, 10);
        using var g = System.Drawing.Graphics.FromImage(bmp);
        using var font = new System.Drawing.Font("Arial", 12f);

        var line = LabelPrintDocument.BuildFittedSecondLine(g, "KAZAN", 0m, isGift: true, font, 600f);

        line.Should().EndWith("HEDİYE");
        line.Should().NotContain("TL");
    }

    [Fact]
    public void ResolveDisplayLabel_uses_DisplayName_when_set()
    {
        var label = MakeLabel("UCxxx_youtube_channel_id", "Örnek Müşteri");
        LabelPrintDocument.ResolveDisplayLabel(label).Should().Be("Örnek Müşteri");
    }

    [Fact]
    public void ResolveDisplayLabel_falls_back_to_Username_when_DisplayName_null()
    {
        var label = MakeLabel("@ayse_y", displayName: null);
        LabelPrintDocument.ResolveDisplayLabel(label).Should().Be("@ayse_y");
    }

    [Fact]
    public void ResolveDisplayLabel_falls_back_to_Username_when_DisplayName_empty()
    {
        var label = MakeLabel("@ayse_y", displayName: "   ");
        LabelPrintDocument.ResolveDisplayLabel(label).Should().Be("@ayse_y");
    }

    [Fact]
    public void ResolveDisplayLabel_trims_DisplayName_whitespace()
    {
        var label = MakeLabel("UCxxx", "  Örnek Müşteri  ");
        LabelPrintDocument.ResolveDisplayLabel(label).Should().Be("Örnek Müşteri");
    }

    /// <summary>Kalıba uyan kanal kimliği: "UC" + 22 karakter (son dördü verilebilir).</summary>
    private static string ChannelId(string tail = "a1B2") => "UC" + new string('x', 22 - tail.Length) + tail;

    [Fact]
    public void ResolveDisplayLabel_prints_the_handle_of_a_channel_id_label()
    {
        var channelId = ChannelId();
        var label = MakeLabel(channelId, "@ornekkanal");

        LabelPrintDocument.ResolveDisplayLabel(label).Should().Be("@ornekkanal");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]      // YouTube adı gelmeyen mesajda boş dize verir
    [InlineData("   ")]
    public void ResolveDisplayLabel_never_prints_the_channel_id_when_DisplayName_is_missing(string? displayName)
    {
        var channelId = ChannelId("Zq_7");
        var label = MakeLabel(channelId, displayName);

        var name = LabelPrintDocument.ResolveDisplayLabel(label);

        name.Should().Be("YouTube …Zq_7", "kâğıda kimliğin tamamı değil, son dört karakterli yer tutucu basılır");
        name.Should().NotContain(channelId);
        LabelPrintDocument.BuildLines(name, "kod 5", 100m)[0].Text.Should().Be("YouTube …Zq_7");
    }

    [Fact]
    public void ResolveDisplayLabel_treats_a_channel_id_shaped_display_name_as_missing()
    {
        // Görünen ad alanına kanal kimliğinin kendisi yazılmış etiket: kâğıda kimlik bu yoldan da basılmaz.
        var channelId = ChannelId("Zq_7");
        var label = MakeLabel(channelId, channelId);

        LabelPrintDocument.ResolveDisplayLabel(label).Should().Be("YouTube …Zq_7");
        LabelPrintDocument.WithPaperNames(new[] { label }, _ => "Örnek Müşteri")[0].DisplayName
            .Should().Be("Örnek Müşteri", "adı yok sayılan etiketin kâğıdı Ad Soyad'la tamamlanır");
    }

    [Theory]
    [InlineData("instagram", "ornek.hesap", "  Görünen Ad  ", "Görünen Ad")]   // görünen ad kırpılır (eskisi gibi)
    [InlineData("instagram", "ornek.hesap", null, "ornek.hesap")]
    [InlineData("tiktok", " bosluklu ", "   ", " bosluklu ")]                  // düşüş kırpılmaz (eskisi gibi)
    [InlineData("youtube", "ornekkanal", "Örnek Müşteri", "Örnek Müşteri")]    // kanal kimliğiyle kayıtlı olmayan YouTube
    public void ResolveDisplayLabel_is_unchanged_for_labels_without_a_channel_id(
        string platform, string username, string? displayName, string expected)
    {
        var label = MakeLabel(username, displayName) with { Platform = platform };

        // Bu işten önceki tanım, birebir.
        var before = !string.IsNullOrWhiteSpace(label.DisplayName) ? label.DisplayName!.Trim() : label.Username;

        LabelPrintDocument.ResolveDisplayLabel(label).Should().Be(before).And.Be(expected);
    }

    // ── WithPaperNames: görünen ad yoksa kâğıda Ad Soyad ─────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void WithPaperNames_prints_the_full_name_when_a_channel_id_label_has_no_display_name(string? displayName)
    {
        var channelId = ChannelId("Zq_7");
        var labels = new[] { MakeLabel("@ayse_y", null), MakeLabel(channelId, displayName) };

        var named = LabelPrintDocument.WithPaperNames(labels, l => l.Username == channelId ? "Örnek Müşteri" : "Başka Ad");

        named.Should().HaveCount(2);
        named[0].Should().BeSameAs(labels[0], "kanal kimliği olmayan etikete dokunulmaz");
        named[1].Id.Should().Be(labels[1].Id, "işaretler etiket kimliğiyle eşleşir");
        named[1].Username.Should().Be(channelId, "kimlik değişmez");
        LabelPrintDocument.ResolveDisplayLabel(named[1]).Should().Be("Örnek Müşteri");
        LabelPrintDocument.ResolveDisplayLabel(named[0]).Should().Be("@ayse_y");
    }

    [Fact]
    public void WithPaperNames_leaves_the_placeholder_when_the_full_name_is_unknown()
    {
        var channelId = ChannelId("Zq_7");
        var labels = new[] { MakeLabel(channelId, null) };

        LabelPrintDocument.WithPaperNames(labels, _ => null).Should().BeSameAs(labels);
        LabelPrintDocument.WithPaperNames(labels, _ => "   ").Should().BeSameAs(labels);
        LabelPrintDocument.WithPaperNames(labels, null).Should().BeSameAs(labels);
        LabelPrintDocument.WithPaperNames(labels, _ => throw new InvalidOperationException("arama düştü"))
            .Should().BeSameAs(labels, "ad araması baskıyı düşürmez");
        LabelPrintDocument.ResolveDisplayLabel(labels[0]).Should().Be("YouTube …Zq_7");
    }

    [Fact]
    public void WithPaperNames_reports_a_failed_lookup_once_per_batch_and_still_returns_the_labels()
    {
        // Ad araması hata verirse baskı sürer (yer tutucu basılır) ama hata sessiz kalmaz: parti başına bir bildirim.
        var first = ChannelId("Zq_7");
        var second = ChannelId("k9Lm");
        var labels = new[] { MakeLabel(first, null), MakeLabel("@ayse_y", null), MakeLabel(second, "") };
        var reports = new List<(Exception Error, int Count)>();

        var named = LabelPrintDocument.WithPaperNames(labels,
            _ => throw new InvalidOperationException("arama düştü"),
            (error, count) => reports.Add((error, count)));

        named.Should().BeSameAs(labels);
        reports.Should().ContainSingle();
        reports[0].Error.Should().BeOfType<InvalidOperationException>();
        reports[0].Count.Should().Be(2, "adı tamamlanamayan iki kanal kimlikli etiket");
    }

    [Fact]
    public void WithPaperNames_keeps_the_names_it_found_when_another_lookup_fails_and_stays_silent_on_success()
    {
        var ok = ChannelId("Zq_7");
        var broken = ChannelId("k9Lm");
        var labels = new[] { MakeLabel(ok, null), MakeLabel(broken, null) };
        var reports = 0;

        var named = LabelPrintDocument.WithPaperNames(labels,
            l => l.Username == ok ? "Örnek Müşteri" : throw new InvalidOperationException("arama düştü"),
            (_, count) => reports += count);

        named[0].DisplayName.Should().Be("Örnek Müşteri");
        named[1].Should().BeSameAs(labels[1]);
        reports.Should().Be(1);

        var silent = 0;
        LabelPrintDocument.WithPaperNames(new[] { MakeLabel(ok, null) }, _ => "Örnek Müşteri", (_, _) => silent++);
        silent.Should().Be(0);
    }

    [Fact]
    public void WithPaperNames_ignores_a_channel_id_shaped_full_name()
    {
        // Ek 2: Ad Soyad alanında kimlik biçiminde bir değer varsa kâğıda o da basılmaz.
        var channelId = ChannelId("Zq_7");
        var labels = new[] { MakeLabel(channelId, null) };

        var named = LabelPrintDocument.WithPaperNames(labels, _ => " " + channelId + " ");

        named.Should().BeSameAs(labels);
        LabelPrintDocument.ResolveDisplayLabel(named[0]).Should().Be("YouTube …Zq_7");
    }

    [Fact]
    public void Printer_logs_a_failed_name_lookup_without_names_or_channel_ids()
    {
        var log = new RecordingLogger();
        var printer = new LabelPrinter(new AppSettings(), log);
        var channelId = ChannelId("Zq_7");

        printer.OnPaperNameLookupFailed(new InvalidOperationException($"Örnek Müşteri {channelId}"), 3);

        var entry = log.Entries.Should().ContainSingle().Subject;
        entry.Level.Should().Be(Microsoft.Extensions.Logging.LogLevel.Warning);
        entry.Message.Should().Contain("InvalidOperationException").And.Contain("3");
        entry.Message.Should().NotContain(channelId).And.NotContain("Örnek Müşteri");
        entry.Exception.Should().BeNull("hata iletisi değer taşıyabilir: günlüğe yalnız türü yazılır");
    }

    private sealed class RecordingLogger : Microsoft.Extensions.Logging.ILogger<LabelPrinter>
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message, Exception? Exception)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception), exception));
    }

    [Fact]
    public void WithPaperNames_never_looks_up_a_label_that_already_has_a_name()
    {
        var labels = new[] { MakeLabel(ChannelId(), "@ornekkanal"), MakeLabel("@ayse_y", null) };
        var lookups = 0;

        var named = LabelPrintDocument.WithPaperNames(labels, _ => { lookups++; return "Örnek Müşteri"; });

        named.Should().BeSameAs(labels);
        lookups.Should().Be(0);
    }

    // ── "DÜZELTME" işareti (K5, 2026-10-12) ────────────────────────────
    // Fiyatı düzeltilmiş etiketin yeniden baskısında küçük kutulu işaret: eski (yanlış fiyatlı) kâğıt da
    // pakette durabilir. Sayfa gerçek yazıcı olmadan bir bit eşleme çizilir; işaretli ve işaretsiz baskı
    // karşılaştırılır.

    private static System.Drawing.Bitmap RenderFirstPage(Label label, IReadOnlySet<string>? corrections,
        AppSettings? settings = null, IReadOnlySet<string>? recipientPays = null)
    {
        settings ??= new AppSettings();
        using var doc = LabelPrintDocument.Build(new[] { label }, settings, printerName: null,
            recipientPaysLabelIds: recipientPays, correctionLabelIds: corrections);
        var w = LabelPrintDocument.MmToHundredths(settings.LabelWidthMm);
        var h = LabelPrintDocument.MmToHundredths(settings.LabelHeightMm);
        var bmp = new System.Drawing.Bitmap(w, h);
        using var g = System.Drawing.Graphics.FromImage(bmp);
        g.Clear(System.Drawing.Color.White);
        var bounds = new System.Drawing.Rectangle(0, 0, w, h);
        var args = new System.Drawing.Printing.PrintPageEventArgs(g, bounds, bounds,
            new System.Drawing.Printing.PageSettings());
        typeof(System.Drawing.Printing.PrintDocument)
            .GetMethod("OnPrintPage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(doc, new object[] { args });
        return bmp;
    }

    [Fact]
    public void Correction_mark_is_drawn_only_for_corrected_labels_in_the_lower_right()
    {
        var label = new Label("l1", "s1", "c1", "instagram", "@ayse", "aldım", "A12", 205m, 1000L, 1000L);

        using var plain = RenderFirstPage(label, null);
        using var marked = RenderFirstPage(label, new HashSet<string> { "l1" });
        using var other = RenderFirstPage(label, new HashSet<string> { "baska" });

        var diff = new List<(int X, int Y)>();
        for (var y = 0; y < plain.Height; y++)
            for (var x = 0; x < plain.Width; x++)
            {
                plain.GetPixel(x, y).Should().Be(other.GetPixel(x, y), "işaret yalnız düzeltilen etikete");
                if (plain.GetPixel(x, y) != marked.GetPixel(x, y)) diff.Add((x, y));
            }

        diff.Should().NotBeEmpty("düzeltilen etiketin kâğıdında işaret var");
        diff.Should().OnlyContain(p => p.X > plain.Width / 2 && p.Y > plain.Height / 2,
            "işaret sağ-alt köşede — ad, mesaj ve fiyatla çakışmaz");
    }

    [Theory]
    [InlineData(12, false)]
    [InlineData(12, true)]
    [InlineData(14, true)]
    [InlineData(16, true)]
    [InlineData(16, false)]
    public void Correction_mark_never_covers_the_printed_text(int messageFontSize, bool recipientPays)
    {
        // Mesaj yazısı büyüyünce (ayarda 6–72) ve ALICI ÖDEMELİ şeridi varken sabit konumlu işaret fiyatın
        // ("… 1205 TL") üstüne biniyordu.
        var settings = new AppSettings { LabelMessageFontSize = messageFontSize };
        var label = new Label("l1", "s1", "c1", "instagram", "@ayse", "kırmızı olanı alıyorum lütfen ayırın",
            "A12", 1205m, 1000L, 1000L);
        var rp = recipientPays ? new HashSet<string> { "l1" } : null;

        using var plain = RenderFirstPage(label, null, settings, rp);
        using var marked = RenderFirstPage(label, new HashSet<string> { "l1" }, settings, rp);

        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        for (var y = 0; y < plain.Height; y++)
            for (var x = 0; x < plain.Width; x++)
                if (plain.GetPixel(x, y) != marked.GetPixel(x, y))
                {
                    minX = Math.Min(minX, x); minY = Math.Min(minY, y);
                    maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y);
                }
        maxX.Should().BeGreaterThan(-1, "işaret basıldı");

        var white = System.Drawing.Color.White.ToArgb();
        var covered = 0;
        for (var y = Math.Max(0, minY - 1); y <= Math.Min(plain.Height - 1, maxY + 1); y++)
            for (var x = Math.Max(0, minX - 1); x <= Math.Min(plain.Width - 1, maxX + 1); x++)
                if (plain.GetPixel(x, y).ToArgb() != white) covered++;
        covered.Should().Be(0, "işaretin kutusu ad, mesaj/fiyat ya da şerit mürekkebine değmez");
    }
}
