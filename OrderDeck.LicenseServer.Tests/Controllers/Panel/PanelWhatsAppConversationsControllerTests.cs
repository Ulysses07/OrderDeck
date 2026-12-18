using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Auth;
using OrderDeck.LicenseServer.Services.WhatsApp;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Controllers.Panel;

public partial class PanelWhatsAppConversationsControllerTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;
    public PanelWhatsAppConversationsControllerTests(ApiFactory f) => _factory = f;

    private sealed record LabelDto(Guid Id, string Name, string Color, DateTimeOffset CreatedAt);
    private sealed record DekontDto(
        string? PayerName, decimal? Amount, DateTimeOffset? PaidAt,
        string? ReferansNo, string ParserConfidence);
    private sealed record ConversationLabelDto(Guid WaLabelId, string Name, string Color, string Source);
    private sealed record ConversationDto(
        Guid Id, string CustomerPhone, string? ProfileName, string Status,
        int UnreadCount, DateTimeOffset? LastMessageAt, DateTimeOffset? WindowExpiresAt,
        List<ConversationLabelDto> Labels, DekontDto? LatestDekont);

    private sealed record SendResponse(
        bool Ok, string? ErrorCode, string? ErrorMessage, Guid? MessageId);

    private sealed record MessageDto(
        Guid Id, string Direction, string Type, string? Body, string Status,
        string? Origin, string? TemplateName, string? MediaMimeType, string? MediaUrl,
        string? ErrorCode, string? ErrorMessage, DateTimeOffset Timestamp);

    private sealed record Seed(HttpClient Client, Guid LicenseId, Guid LabelId, Guid ConversationId);

    private async Task<Seed> SeedAsync(string? phone = null)
    {
        var (client, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(_factory);
        var licenseId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.Licenses.Add(new License
            {
                Id = licenseId, CustomerId = customerId,
                LicenseKey = "LDK-WACNV-" + Guid.NewGuid().ToString("N"),
                SkuCode = "STD", ActivationSlots = 1,
                IssuedAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
            });
            db.WaConversations.Add(new WaConversation
            {
                Id = conversationId, LicenseId = licenseId,
                CustomerPhone = phone ?? TestPhone.NewE164()[1..], PhoneNumberId = "PNID_1",
                ProfileName = "Ayşe", Status = "open", UnreadCount = 2,
                LastMessageAt = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var created = await client.PostAsJsonAsync(
            "/api/panel/whatsapp-labels", new { name = "Dekont geldi", color = "#eab308" });
        var label = (await created.Content.ReadFromJsonAsync<LabelDto>())!;

        return new Seed(client, licenseId, label.Id, conversationId);
    }

    [Fact]
    public async Task Lists_conversations_with_no_labels_initially()
    {
        var telefon = TestPhone.NewE164()[1..];
        var s = await SeedAsync(telefon);

        var list = await s.Client.GetFromJsonAsync<List<ConversationDto>>(
            "/api/panel/whatsapp-conversations");

        var row = list!.Single(c => c.Id == s.ConversationId);
        row.CustomerPhone.Should().Be(telefon);
        row.ProfileName.Should().Be("Ayşe");
        row.UnreadCount.Should().Be(2);
        row.Labels.Should().BeEmpty();
        row.LatestDekont.Should().BeNull();
    }

    [Fact]
    public async Task Attaching_a_label_by_hand_marks_it_manual()
    {
        var s = await SeedAsync();

        var resp = await s.Client.PostAsync(
            $"/api/panel/whatsapp-conversations/{s.ConversationId}/labels/{s.LabelId}", null);
        resp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var list = await s.Client.GetFromJsonAsync<List<ConversationDto>>(
            "/api/panel/whatsapp-conversations");

        var label = list!.Single(c => c.Id == s.ConversationId).Labels.Single();
        label.WaLabelId.Should().Be(s.LabelId);
        label.Name.Should().Be("Dekont geldi");
        label.Color.Should().Be("#eab308");
        label.Source.Should().Be("manual");
    }

    [Fact]
    public async Task Attaching_the_same_label_twice_is_harmless()
    {
        var s = await SeedAsync();
        var url = $"/api/panel/whatsapp-conversations/{s.ConversationId}/labels/{s.LabelId}";

        (await s.Client.PostAsync(url, null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await s.Client.PostAsync(url, null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var list = await s.Client.GetFromJsonAsync<List<ConversationDto>>(
            "/api/panel/whatsapp-conversations");
        list!.Single(c => c.Id == s.ConversationId).Labels.Should().ContainSingle();
    }

    [Fact]
    public async Task Removing_a_label_works_even_when_the_server_attached_it()
    {
        var s = await SeedAsync();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            db.WaConversationLabels.Add(new WaConversationLabel
            {
                Id = Guid.NewGuid(), LicenseId = s.LicenseId,
                ConversationId = s.ConversationId, WaLabelId = s.LabelId,
                Source = "auto", CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var resp = await s.Client.DeleteAsync(
            $"/api/panel/whatsapp-conversations/{s.ConversationId}/labels/{s.LabelId}");
        resp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var list = await s.Client.GetFromJsonAsync<List<ConversationDto>>(
            "/api/panel/whatsapp-conversations");
        list!.Single(c => c.Id == s.ConversationId).Labels.Should().BeEmpty();
    }

    [Fact]
    public async Task Filtering_by_label_returns_only_matching_conversations()
    {
        var s = await SeedAsync();

        Guid otherConversationId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            otherConversationId = Guid.NewGuid();
            db.WaConversations.Add(new WaConversation
            {
                Id = otherConversationId, LicenseId = s.LicenseId,
                CustomerPhone = TestPhone.NewE164()[1..], PhoneNumberId = "PNID_1",
                Status = "open", CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        // İkinci etiket şart: tek etiket olsaydı "bu etiket" ile "herhangi bir
        // etiket" ayırt edilemez, filtre koşulu silinse bile test yeşil kalırdı.
        var second = await s.Client.PostAsJsonAsync(
            "/api/panel/whatsapp-labels", new { name = "İnsan baksın", color = "#ef4444" });
        var otherLabel = (await second.Content.ReadFromJsonAsync<LabelDto>())!;

        await s.Client.PostAsync(
            $"/api/panel/whatsapp-conversations/{s.ConversationId}/labels/{s.LabelId}", null);
        await s.Client.PostAsync(
            $"/api/panel/whatsapp-conversations/{otherConversationId}/labels/{otherLabel.Id}", null);

        var filtered = await s.Client.GetFromJsonAsync<List<ConversationDto>>(
            $"/api/panel/whatsapp-conversations?labelId={s.LabelId}");

        filtered!.Should().ContainSingle().Which.Id.Should().Be(s.ConversationId);
        filtered.Should().NotContain(c => c.Id == otherConversationId);
    }

    [Fact]
    public async Task The_latest_parsed_dekont_is_surfaced_next_to_the_labels()
    {
        var s = await SeedAsync();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();

            // İki dekont: eski ve yeni. Panelde güncel olan işe yarar.
            //
            // Satırların YAZILMA sırası mesaj sırasının bilerek tersi: gecikmeli
            // bir webhook eski mesajı sonradan yazar. Yani eski mesajın CreatedAt'i
            // yeni mesajınkinden büyük. Böylece doğru cevabı yalnızca mesajın
            // Timestamp'ine göre sıralamak verir, satır yazma anına göre değil.
            void SeedDekont(
                string wamId, string payer, decimal amount,
                int timestampMinutesAgo, int createdAtMinutesAgo)
            {
                var messageId = Guid.NewGuid();
                db.WaMessages.Add(new WaMessage
                {
                    Id = messageId, ConversationId = s.ConversationId, LicenseId = s.LicenseId,
                    WamId = wamId, Direction = "in", Type = "document",
                    Status = "received",
                    Timestamp = DateTimeOffset.UtcNow.AddMinutes(-timestampMinutesAgo),
                    CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-createdAtMinutesAgo),
                });
                db.WaDekontExtractions.Add(new WaDekontExtraction
                {
                    WaMessageId = messageId, LicenseId = s.LicenseId,
                    PayerName = payer, Amount = amount,
                    PaidAt = DateTimeOffset.UtcNow.AddMinutes(-timestampMinutesAgo),
                    ReferansNo = "REF" + wamId, PdfHash = "h" + wamId,
                    ParserConfidence = "High",
                    CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-createdAtMinutesAgo),
                });
            }

            SeedDekont("wamid.old", "ESKİ GÖNDEREN", 100m, timestampMinutesAgo: 60, createdAtMinutesAgo: 1);
            SeedDekont("wamid.new", "ÖRNEK MÜŞTERİ", 1250.50m, timestampMinutesAgo: 1, createdAtMinutesAgo: 60);

            await db.SaveChangesAsync();
        }

        var list = await s.Client.GetFromJsonAsync<List<ConversationDto>>(
            "/api/panel/whatsapp-conversations");

        var dekont = list!.Single(c => c.Id == s.ConversationId).LatestDekont;
        dekont.Should().NotBeNull();
        dekont!.PayerName.Should().Be("ÖRNEK MÜŞTERİ");
        dekont.Amount.Should().Be(1250.50m);
        dekont.ReferansNo.Should().Be("REFwamid.new");
        dekont.ParserConfidence.Should().Be("High");
    }

    [Fact]
    public async Task Another_broadcasters_conversation_is_not_reachable()
    {
        var mine = await SeedAsync();
        var theirs = await SeedAsync();

        var list = await mine.Client.GetFromJsonAsync<List<ConversationDto>>(
            "/api/panel/whatsapp-conversations");
        list!.Should().NotContain(c => c.Id == theirs.ConversationId);

        var resp = await mine.Client.PostAsync(
            $"/api/panel/whatsapp-conversations/{theirs.ConversationId}/labels/{mine.LabelId}", null);
        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Another_broadcasters_label_cannot_be_detached()
    {
        var mine = await SeedAsync();
        var theirs = await SeedAsync();

        await mine.Client.PostAsync(
            $"/api/panel/whatsapp-conversations/{mine.ConversationId}/labels/{mine.LabelId}", null);

        await theirs.Client.DeleteAsync(
            $"/api/panel/whatsapp-conversations/{mine.ConversationId}/labels/{mine.LabelId}");

        // Durum kodu iki türlü de NoContent (kaldırma idempotent), o yüzden asıl
        // kanıt etiketin ayakta kalması: koruma olmasa sessizce silinmiş olurdu.
        var list = await mine.Client.GetFromJsonAsync<List<ConversationDto>>(
            "/api/panel/whatsapp-conversations");
        list!.Single(c => c.Id == mine.ConversationId)
            .Labels.Should().ContainSingle().Which.WaLabelId.Should().Be(mine.LabelId);
    }

    private static void SeedMessage(
        LicenseDbContext db, Seed s, string wamId, string direction, string? body,
        int timestampMinutesAgo, int createdAtMinutesAgo,
        string type = "text", string? mediaKey = null, string? mediaMime = null)
    {
        db.WaMessages.Add(new WaMessage
        {
            Id = Guid.NewGuid(), ConversationId = s.ConversationId, LicenseId = s.LicenseId,
            WamId = wamId, Direction = direction, Type = type, Body = body,
            MediaR2Key = mediaKey, MediaMimeType = mediaMime,
            Status = direction == "in" ? "received" : "delivered",
            Origin = direction == "out" ? "panel" : null,
            Timestamp = DateTimeOffset.UtcNow.AddMinutes(-timestampMinutesAgo),
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-createdAtMinutesAgo),
        });
    }

    [Fact]
    public async Task Messages_come_back_oldest_first_by_the_time_meta_stamped_them()
    {
        var s = await SeedAsync();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();

            // Satır YAZILMA sırası mesaj sırasının bilerek tersi: gecikmeli webhook
            // eski mesajı sonradan yazar. Doğru cevabı yalnız Timestamp sıralaması
            // verir; CreatedAt'e göre sıralansaydı sohbet ters görünürdü.
            SeedMessage(db, s, "wamid.a", "in", "Merhaba", timestampMinutesAgo: 30, createdAtMinutesAgo: 1);
            SeedMessage(db, s, "wamid.b", "out", "Buyurun", timestampMinutesAgo: 20, createdAtMinutesAgo: 30);
            SeedMessage(db, s, "wamid.c", "in", "1250 TL gönderdim", timestampMinutesAgo: 10, createdAtMinutesAgo: 20);
            await db.SaveChangesAsync();
        }

        var messages = await s.Client.GetFromJsonAsync<List<MessageDto>>(
            $"/api/panel/whatsapp-conversations/{s.ConversationId}/messages");

        messages.Should().NotBeNull();
        messages!.Select(m => m.Body).Should()
            .ContainInOrder("Merhaba", "Buyurun", "1250 TL gönderdim");
        messages!.Select(m => m.Direction).Should().ContainInOrder("in", "out", "in");
        messages!.Single(m => m.Body == "Buyurun").Origin.Should().Be("panel");
    }

    // Uzun bir sohbette istenen "en yeni N", "en eski N" değil: yayıncı ekranı
    // açtığında son yazışmayı görmeli, aylar önceki ilk mesajı değil.
    [Fact]
    public async Task A_limit_keeps_the_newest_messages_not_the_oldest()
    {
        var s = await SeedAsync();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            for (var i = 0; i < 5; i++)
                SeedMessage(db, s, $"wamid.n{i}", "in", $"mesaj {i}",
                    timestampMinutesAgo: 100 - i, createdAtMinutesAgo: 100 - i);
            await db.SaveChangesAsync();
        }

        var messages = await s.Client.GetFromJsonAsync<List<MessageDto>>(
            $"/api/panel/whatsapp-conversations/{s.ConversationId}/messages?limit=2");

        messages!.Select(m => m.Body).Should().Equal("mesaj 3", "mesaj 4");
    }

    // Medyanın kendisi R2'de; panele giden şey kısa ömürlü imzalı link.
    // Testte depo InMemory (Provider=stub) olduğu için link "memory://" ile
    // başlıyor — önemli olan biçimi değil, anahtarı olan mesaja link ÜRETİLMESİ.
    [Fact]
    public async Task A_media_message_comes_back_with_a_download_link()
    {
        var s = await SeedAsync();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            SeedMessage(db, s, "wamid.img", "in", "dekont", 5, 5,
                type: "image", mediaKey: $"wa/{s.LicenseId:N}/2026/09/media-1.jpg",
                mediaMime: "image/jpeg");
            await db.SaveChangesAsync();
        }

        var messages = await s.Client.GetFromJsonAsync<List<MessageDto>>(
            $"/api/panel/whatsapp-conversations/{s.ConversationId}/messages");

        var media = messages!.Single();
        media.Type.Should().Be("image");
        media.MediaMimeType.Should().Be("image/jpeg");
        media.MediaUrl.Should().NotBeNullOrWhiteSpace();
        media.MediaUrl.Should().Contain("media-1.jpg");
    }

    // Geçmiş senkronundan (coexistence) gelen mesajlarda medya bilerek
    // indirilmiyor; indirme başarısız olduğunda da anahtar yazılmıyor. İki
    // durumda da uydurma link üretmek, panelde kırık görsel demek olurdu.
    [Fact]
    public async Task A_media_message_without_a_stored_file_has_no_link()
    {
        var s = await SeedAsync();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            SeedMessage(db, s, "wamid.hist", "in", null, 5, 5,
                type: "image", mediaKey: null, mediaMime: "image/jpeg");
            await db.SaveChangesAsync();
        }

        var messages = await s.Client.GetFromJsonAsync<List<MessageDto>>(
            $"/api/panel/whatsapp-conversations/{s.ConversationId}/messages");

        var media = messages!.Single();
        media.Type.Should().Be("image");
        media.MediaUrl.Should().BeNull();
    }

    [Fact]
    public async Task Marking_a_conversation_read_clears_the_badge()
    {
        var s = await SeedAsync();   // UnreadCount = 2 ile geliyor

        var resp = await s.Client.PostAsync(
            $"/api/panel/whatsapp-conversations/{s.ConversationId}/read", null);
        resp.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var list = await s.Client.GetFromJsonAsync<List<ConversationDto>>(
            "/api/panel/whatsapp-conversations");
        list!.Single(c => c.Id == s.ConversationId).UnreadCount.Should().Be(0);
    }

    // Panel bu GET'i yeniden odaklanmada ve arka planda tazeliyor. Okuma yan
    // etkili olsaydı rozet, yayıncı sohbete hiç bakmadan sessizce sıfırlanırdı.
    [Fact]
    public async Task Reading_the_messages_does_not_silently_clear_the_badge()
    {
        var s = await SeedAsync();

        await s.Client.GetFromJsonAsync<List<MessageDto>>(
            $"/api/panel/whatsapp-conversations/{s.ConversationId}/messages");

        var list = await s.Client.GetFromJsonAsync<List<ConversationDto>>(
            "/api/panel/whatsapp-conversations");
        list!.Single(c => c.Id == s.ConversationId).UnreadCount.Should().Be(2);
    }

    [Fact]
    public async Task Another_broadcasters_messages_cannot_be_read()
    {
        var mine = await SeedAsync();
        var theirs = await SeedAsync();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            SeedMessage(db, theirs, "wamid.secret", "in", "gizli", 5, 5);
            await db.SaveChangesAsync();
        }

        var resp = await mine.Client.GetAsync(
            $"/api/panel/whatsapp-conversations/{theirs.ConversationId}/messages");
        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var read = await mine.Client.PostAsync(
            $"/api/panel/whatsapp-conversations/{theirs.ConversationId}/read", null);
        read.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Rozet ayakta kalmalı: koruma olmasa başkasının sohbeti okundu sayılırdı.
        var list = await theirs.Client.GetFromJsonAsync<List<ConversationDto>>(
            "/api/panel/whatsapp-conversations");
        list!.Single(c => c.Id == theirs.ConversationId).UnreadCount.Should().Be(2);
    }

    [Fact]
    public async Task A_label_from_another_broadcaster_cannot_be_attached()
    {
        var mine = await SeedAsync();
        var theirs = await SeedAsync();

        var resp = await mine.Client.PostAsync(
            $"/api/panel/whatsapp-conversations/{mine.ConversationId}/labels/{theirs.LabelId}", null);

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>Gönderim için bağlı bir hesap ŞART; ayrıca 24s penceresi
    /// <c>LastInboundAt</c>'ten hesaplandığı için onu da buradan kurguluyoruz.</summary>
    private async Task ConnectWhatsAppAsync(Seed s, DateTimeOffset lastInboundAt)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var accounts = scope.ServiceProvider.GetRequiredService<WhatsAppAccountService>();

        db.WhatsAppAccounts.Add(new WhatsAppAccount
        {
            Id = Guid.NewGuid(), LicenseId = s.LicenseId,
            WabaId = "WABA_" + Guid.NewGuid().ToString("N")[..8],
            PhoneNumberId = "PNID_1", DisplayPhoneNumber = TestPhone.NewE164(),
            AccessTokenProtected = accounts.ProtectToken("token"),
            Status = "active", ConnectedAt = DateTimeOffset.UtcNow,
        });

        var convo = await db.WaConversations.SingleAsync(c => c.Id == s.ConversationId);
        convo.LastInboundAt = lastInboundAt;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task A_reply_goes_out_and_shows_up_in_the_thread()
    {
        var s = await SeedAsync();
        await ConnectWhatsAppAsync(s, DateTimeOffset.UtcNow.AddHours(-1));

        var resp = await s.Client.PostAsJsonAsync(
            $"/api/panel/whatsapp-conversations/{s.ConversationId}/send",
            new { text = "  Kargonuz yola çıktı  " });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = (await resp.Content.ReadFromJsonAsync<SendResponse>())!;
        body.Ok.Should().BeTrue();

        var messages = await s.Client.GetFromJsonAsync<List<MessageDto>>(
            $"/api/panel/whatsapp-conversations/{s.ConversationId}/messages");

        var sent = messages!.Single(m => m.Id == body.MessageId);
        sent.Direction.Should().Be("out");
        sent.Origin.Should().Be("panel");
        sent.Status.Should().Be("sent");
        // Kenar boşlukları kırpılmalı: kutuya yapıştırılan metnin sonundaki
        // satır sonu, gönderilen mesajda görünmemeli.
        sent.Body.Should().Be("Kargonuz yola çıktı");
    }

    // Pencere kapalıyken Meta 131047 ile reddediyor. Uç bunu ÖNDEN kesip sebebi
    // gövdede söylüyor; 4xx dönseydi panel bunu genel ağ hatasına indirger,
    // yayıncı "neden gitmedi" sorusunun cevabını hiç göremezdi.
    [Fact]
    public async Task A_reply_is_refused_when_the_24h_window_is_closed()
    {
        var s = await SeedAsync();
        await ConnectWhatsAppAsync(s, DateTimeOffset.UtcNow.AddHours(-25));

        var resp = await s.Client.PostAsJsonAsync(
            $"/api/panel/whatsapp-conversations/{s.ConversationId}/send",
            new { text = "merhaba" });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = (await resp.Content.ReadFromJsonAsync<SendResponse>())!;
        body.Ok.Should().BeFalse();
        body.ErrorCode.Should().Be("window_closed");
        body.MessageId.Should().BeNull();

        var messages = await s.Client.GetFromJsonAsync<List<MessageDto>>(
            $"/api/panel/whatsapp-conversations/{s.ConversationId}/messages");
        messages!.Should().NotContain(m => m.Direction == "out");
    }

    [Fact]
    public async Task Another_broadcasters_conversation_cannot_be_replied_to()
    {
        var mine = await SeedAsync();
        var theirs = await SeedAsync();
        await ConnectWhatsAppAsync(theirs, DateTimeOffset.UtcNow.AddHours(-1));

        var resp = await mine.Client.PostAsJsonAsync(
            $"/api/panel/whatsapp-conversations/{theirs.ConversationId}/send",
            new { text = "başkasının müşterisi" });

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var messages = await theirs.Client.GetFromJsonAsync<List<MessageDto>>(
            $"/api/panel/whatsapp-conversations/{theirs.ConversationId}/messages");
        messages!.Should().BeEmpty();
    }

    [Fact]
    public async Task An_empty_reply_never_reaches_meta()
    {
        var s = await SeedAsync();
        await ConnectWhatsAppAsync(s, DateTimeOffset.UtcNow.AddHours(-1));

        var resp = await s.Client.PostAsJsonAsync(
            $"/api/panel/whatsapp-conversations/{s.ConversationId}/send",
            new { text = "   \n  " });

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // Meta'nın gövde sınırı 4096; aşanı Graph reddediyor. Göndermeden kesmek
    // hem boşuna çağrıyı hem "failed" satırını önlüyor.
    [Fact]
    public async Task A_reply_longer_than_metas_limit_is_cut_before_the_call()
    {
        var s = await SeedAsync();
        await ConnectWhatsAppAsync(s, DateTimeOffset.UtcNow.AddHours(-1));

        var resp = await s.Client.PostAsJsonAsync(
            $"/api/panel/whatsapp-conversations/{s.ConversationId}/send",
            new { text = new string('a', 4097) });

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var messages = await s.Client.GetFromJsonAsync<List<MessageDto>>(
            $"/api/panel/whatsapp-conversations/{s.ConversationId}/messages");
        messages!.Should().BeEmpty();
    }

    // Panel yazma kutusunu bu değerle kilitliyor. Boolean dönseydi pencere
    // önbellekteki cevap bayatlarken kapanır, kutu açık kalırdı.
    [Fact]
    public async Task The_window_deadline_is_exposed_so_the_panel_can_lock_the_box()
    {
        var s = await SeedAsync();

        var before = await s.Client.GetFromJsonAsync<List<ConversationDto>>(
            "/api/panel/whatsapp-conversations");
        // Müşteri hiç yazmadıysa pencere hiç açılmamıştır — "şu an kapalı" ile
        // aynı şey değil, panel bunu ayrı anlatıyor.
        before!.Single(c => c.Id == s.ConversationId).WindowExpiresAt.Should().BeNull();

        var lastInbound = DateTimeOffset.UtcNow.AddHours(-3);
        await ConnectWhatsAppAsync(s, lastInbound);

        var after = await s.Client.GetFromJsonAsync<List<ConversationDto>>(
            "/api/panel/whatsapp-conversations");
        after!.Single(c => c.Id == s.ConversationId).WindowExpiresAt
            .Should().BeCloseTo(lastInbound.AddHours(24), TimeSpan.FromSeconds(1));
    }

    private Task<HttpResponseMessage> SendTemplateAsync(
        Seed s, object payload, Guid? conversationId = null) =>
        s.Client.PostAsJsonAsync(
            $"/api/panel/whatsapp-conversations/{conversationId ?? s.ConversationId}/send-template",
            payload);

    // Şablonun varlık sebebi bu: pencere kapalıyken gönderilebilen tek mesaj
    // türü. Serbest metin burada window_closed alırdı.
    [Fact]
    public async Task A_template_goes_out_even_though_the_window_is_closed()
    {
        var s = await SeedAsync();
        await ConnectWhatsAppAsync(s, DateTimeOffset.UtcNow.AddHours(-25));

        var resp = await SendTemplateAsync(s, new
        {
            name = "odeme_hatirlatma",
            language = "tr",
            @params = new[] { "Ayşe", "250" },
        });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = (await resp.Content.ReadFromJsonAsync<SendResponse>())!;
        body.Ok.Should().BeTrue();

        var messages = await s.Client.GetFromJsonAsync<List<MessageDto>>(
            $"/api/panel/whatsapp-conversations/{s.ConversationId}/messages");

        var sent = messages!.Single(m => m.Id == body.MessageId);
        sent.Direction.Should().Be("out");
        sent.Type.Should().Be("template");
        sent.Origin.Should().Be("panel");
        sent.TemplateName.Should().Be("odeme_hatirlatma");
        // Onaylı gövde Meta'da duruyor; sohbette "hangi değerlerle gitti"
        // sorusunu yalnız parametreler cevaplayabiliyor.
        sent.Body.Should().Be("Ayşe | 250");
    }

    [Fact]
    public async Task A_template_without_parameters_can_be_sent()
    {
        var s = await SeedAsync();
        await ConnectWhatsAppAsync(s, DateTimeOffset.UtcNow.AddHours(-25));

        var resp = await SendTemplateAsync(s, new { name = "hello_world", language = "en_US" });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await resp.Content.ReadFromJsonAsync<SendResponse>())!.Ok.Should().BeTrue();
    }

    [Fact]
    public async Task Another_broadcasters_conversation_cannot_be_sent_a_template()
    {
        var mine = await SeedAsync();
        var theirs = await SeedAsync();
        await ConnectWhatsAppAsync(theirs, DateTimeOffset.UtcNow.AddHours(-25));

        var resp = await SendTemplateAsync(
            mine, new { name = "hello_world", language = "en_US" }, theirs.ConversationId);

        resp.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var messages = await theirs.Client.GetFromJsonAsync<List<MessageDto>>(
            $"/api/panel/whatsapp-conversations/{theirs.ConversationId}/messages");
        messages!.Should().BeEmpty();
    }

    // Meta parametre içinde satır sonu/sekme/4+ boşluk kabul etmiyor ve hatası
    // (132000) kriptik. Şablon ÜCRETLİ olduğu için yanlış çağrıyı hiç yapmamak
    // yayıncının parasını koruyor.
    [Theory]
    [InlineData("iki\nsatır")]
    [InlineData("sekme\tli")]
    [InlineData("çok    boşluk")]
    public async Task A_parameter_meta_would_reject_never_reaches_it(string value)
    {
        var s = await SeedAsync();
        await ConnectWhatsAppAsync(s, DateTimeOffset.UtcNow.AddHours(-25));

        var resp = await SendTemplateAsync(s, new
        {
            name = "odeme_hatirlatma",
            language = "tr",
            @params = new[] { value },
        });

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var messages = await s.Client.GetFromJsonAsync<List<MessageDto>>(
            $"/api/panel/whatsapp-conversations/{s.ConversationId}/messages");
        messages!.Should().BeEmpty();
    }

    // Boş parametre Meta'da yer tutucuyu boş bırakmıyor, mesajı komple
    // reddettiriyor — üstelik yayıncı alanı doldurmayı unuttuğunu anlamıyor.
    [Fact]
    public async Task An_empty_parameter_never_reaches_meta()
    {
        var s = await SeedAsync();
        await ConnectWhatsAppAsync(s, DateTimeOffset.UtcNow.AddHours(-25));

        var resp = await SendTemplateAsync(s, new
        {
            name = "odeme_hatirlatma",
            language = "tr",
            @params = new[] { "Ayşe", "   " },
        });

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("Odeme_Hatirlatma", "tr")]   // büyük harf — Meta'nın alfabesinde yok
    [InlineData("odeme hatirlatma", "tr")]   // boşluk
    [InlineData("", "tr")]
    [InlineData("odeme_hatirlatma", "türkçe")]
    [InlineData("odeme_hatirlatma", "")]
    public async Task A_malformed_template_reference_is_refused(string name, string language)
    {
        var s = await SeedAsync();
        await ConnectWhatsAppAsync(s, DateTimeOffset.UtcNow.AddHours(-25));

        var resp = await SendTemplateAsync(s, new { name, language });

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // Bağlı hesabı olmayan lisans için şablon da gönderilemez; sebebi gövdede
    // taşınıyor (serbest metinle aynı sözleşme).
    [Fact]
    public async Task A_template_needs_a_connected_account()
    {
        var s = await SeedAsync();

        var resp = await SendTemplateAsync(s, new { name = "hello_world", language = "en_US" });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = (await resp.Content.ReadFromJsonAsync<SendResponse>())!;
        body.Ok.Should().BeFalse();
        body.ErrorCode.Should().Be("no_account");
    }

    private sealed record DroppedInboundDto(
        int CustomerCount, int MessageCount,
        DateTimeOffset? FirstSeenAt, DateTimeOffset? LastSeenAt);

    private static async Task<DroppedInboundDto> GetDroppedAsync(Seed s) =>
        (await s.Client.GetFromJsonAsync<DroppedInboundDto>(
            "/api/panel/whatsapp-conversations/dropped-inbound"))!;

    private async Task AddDroppedAsync(
        Guid licenseId, string bsuId, int count, DateTimeOffset first, DateTimeOffset last)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        db.WaDroppedInbounds.Add(new WaDroppedInbound
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, BsuId = bsuId,
            PhoneNumberId = "PNID_1", MessageCount = count,
            FirstSeenAt = first, LastSeenAt = last,
        });
        await db.SaveChangesAsync();
    }

    // Kayıp yokken 404 değil sıfırlı gövde: panel "veri yok" ile "kayıp yok"u
    // ayırt etmek zorunda kalmasın.
    [Fact]
    public async Task Hic_dusen_mesaj_yoksa_sifir_doner()
    {
        var s = await SeedAsync();

        var body = await GetDroppedAsync(s);

        body.CustomerCount.Should().Be(0);
        body.MessageCount.Should().Be(0);
        body.FirstSeenAt.Should().BeNull();
        body.LastSeenAt.Should().BeNull();
    }

    // Satır sayısı kaç MÜŞTERİ, MessageCount toplamı kaç mesaj — ikisi ayrı
    // soru ve uyarı metni ikisini de kullanıyor. Damgalar da iki uçtan:
    // "ne zamandan beri" ile "en son ne zaman" farklı satırlardan gelebilir.
    [Fact]
    public async Task Musteri_sayisi_ile_mesaj_sayisi_ayri_toplanir()
    {
        var s = await SeedAsync();
        var ilk = DateTimeOffset.UtcNow.AddDays(-9);
        var son = DateTimeOffset.UtcNow.AddHours(-2);

        await AddDroppedAsync(s.LicenseId, "US.1", 7, ilk, DateTimeOffset.UtcNow.AddDays(-5));
        await AddDroppedAsync(s.LicenseId, "US.2", 4, DateTimeOffset.UtcNow.AddDays(-3), son);

        var body = await GetDroppedAsync(s);

        body.CustomerCount.Should().Be(2);
        body.MessageCount.Should().Be(11);
        body.FirstSeenAt.Should().BeCloseTo(ilk, TimeSpan.FromSeconds(1));
        body.LastSeenAt.Should().BeCloseTo(son, TimeSpan.FromSeconds(1));
    }

    // Uyarı "senin müşterin sana yazdı" diyor. Başka yayıncının hattındaki
    // kayıp sızsaydı, yayıncıyı hiç yaşamadığı bir kayba inandırırdı.
    [Fact]
    public async Task Baska_yayincinin_kaybi_sizmaz()
    {
        var mine = await SeedAsync();
        var theirs = await SeedAsync();

        await AddDroppedAsync(
            theirs.LicenseId, "US.9", 99,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        var body = await GetDroppedAsync(mine);

        body.CustomerCount.Should().Be(0);
        body.MessageCount.Should().Be(0);
    }

    [Fact]
    public async Task Kimliksiz_istek_401_alir()
    {
        var anon = _factory.CreateClient();

        var resp = await anon.GetAsync("/api/panel/whatsapp-conversations/dropped-inbound");

        resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // ---- Y16: bölüm seçimi ----

    /// <summary>
    /// Eleman L2'ye bağlı, hesabın ilk etkin lisansı L1. WhatsApp X'teki gibi ilk etkin lisansta çalışır: yalnız
    /// <c>whatsapp</c> açık eleman L1'in sohbetlerini, mesajlarını, etiketlerini ve şablonlarını görür, mesajı L1'in
    /// hattından gönderir. L2'nin ve yabancı hesabın sohbetiyle okuma, gönderim ve etiket değişikliği yapılamaz.
    /// Ödeme kapalıyken ayrıştırılmış dekont null; ödeme açılınca önizleme yalnız ödeyen adı ve tutarla gelir,
    /// kapanınca sonraki istekte yine null. Sahip tam dekontu görür. Dokuz seçimle bile numara bağlama uçları 403
    /// alır ve Meta'ya hiçbir çağrı gitmez.
    /// </summary>
    [Fact]
    public async Task Sohbet_IlkEtkinLisans_Dekontsuz_BaglamaYasak()
    {
        await using var factory = new WaAccessFactory();
        var (owner, customerId, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var now = DateTimeOffset.UtcNow;

        // Davet anında hesabın tek etkin lisansı L2: eleman ona bağlanır. L1 sonra eklenir ama veriliş sırası daha
        // eski; hesabın ilk etkin lisansı artık L1.
        var l2 = await AddWaLicenseAsync(factory, customerId, now.AddDays(-1));
        var member = await InviteAsync(factory, owner, PanelSection.WhatsApp);
        var l1 = await AddWaLicenseAsync(factory, customerId, now.AddDays(-2));
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            (await db.OperatorUsers.Where(o => o.Id == member.Id).Select(o => o.LicenseId).SingleAsync())
                .Should().Be(l2, "davet o anki ilk etkin lisansa bağlar");
        }

        var (foreignOwner, foreignCustomer, _) = await CustomerAuthHelper.CreateAuthenticatedClientAsync(factory);
        var lf = await AddWaLicenseAsync(factory, foreignCustomer, now.AddDays(-3));

        var w1 = await SeedWhatsAppAsync(factory, l1);
        var w2 = await SeedWhatsAppAsync(factory, l2);
        var wf = await SeedWhatsAppAsync(factory, lf);
        // Her lisansın aynı olaya kendi etiketini bağlayan kuralı ve kendi düşen-mesaj sayacı (farklı sayılarla).
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            foreach (var (seed, droppedCount) in new[] { (w1, 7), (w2, 11), (wf, 13) })
            {
                db.WaLabelRules.Add(new WaLabelRule
                {
                    Id = Guid.NewGuid(), LicenseId = seed.LicenseId, EventKey = WaLabelEvent.OrderReceived,
                    WaLabelId = seed.LabelId, CreatedAt = now,
                });
                db.WaDroppedInbounds.Add(new WaDroppedInbound
                {
                    Id = Guid.NewGuid(), LicenseId = seed.LicenseId, BsuId = $"bsu-{Guid.NewGuid():N}",
                    PhoneNumberId = seed.PhoneNumberId, MessageCount = droppedCount,
                    FirstSeenAt = now.AddHours(-2), LastSeenAt = now.AddHours(-1),
                });
            }
            await db.SaveChangesAsync();
        }
        var c = member.Client;

        // 1) Yalnız whatsapp: L1'in sohbeti, dekont özeti yok.
        var list = await GetJsonAsync(c, "/api/panel/whatsapp-conversations");
        list.EnumerateArray().Select(x => x.GetProperty("id").GetGuid())
            .Should().Equal(new[] { w1.ConversationId }, "WhatsApp hesabın ilk etkin lisansında; L2 ve yabancı yok");
        var row = list.EnumerateArray().Single();
        row.GetProperty("unreadCount").GetInt32().Should().Be(3);
        row.GetProperty("labels").EnumerateArray().Select(x => x.GetProperty("waLabelId").GetGuid())
            .Should().Equal(w1.LabelId);
        row.GetProperty("latestDekont").ValueKind.Should().Be(JsonValueKind.Null, "ödemeler kapalı");
        list.GetRawText().Should().NotContain(w1.PayerName).And.NotContain(w1.ReferansNo);

        // Mesajlar, etiketler, kurallar ve üç şablon okuması L1'den.
        var messages = await GetJsonAsync(c, $"/api/panel/whatsapp-conversations/{w1.ConversationId}/messages");
        messages.EnumerateArray().Select(x => x.GetProperty("id").GetGuid()).Should().Equal(w1.MessageId);
        (await GetJsonAsync(c, "/api/panel/whatsapp-labels")).EnumerateArray()
            .Select(x => x.GetProperty("id").GetGuid()).Should().Equal(w1.LabelId);
        // Kurallar L1'den: olaya bağlı etiket L1'inki; L2'nin ve yabancının kuralı (aynı olay) görünmez.
        var rules = await GetJsonAsync(c, "/api/panel/whatsapp-label-rules");
        rules.EnumerateArray().Single(r => r.GetProperty("eventKey").GetString() == nameof(WaLabelEvent.OrderReceived))
            .GetProperty("waLabelId").GetGuid().Should().Be(w1.LabelId);
        rules.EnumerateArray().Where(r => r.GetProperty("waLabelId").ValueKind != JsonValueKind.Null)
            .Select(r => r.GetProperty("waLabelId").GetGuid()).Should().Equal(w1.LabelId);
        rules.GetRawText().Should().NotContain(w2.LabelId.ToString()).And.NotContain(wf.LabelId.ToString());
        // Düşen mesaj sayacı da L1'den (L1: 7, L2: 11, yabancı: 13).
        var dropped = await GetJsonAsync(c, "/api/panel/whatsapp-conversations/dropped-inbound");
        (dropped.GetProperty("customerCount").GetInt32(), dropped.GetProperty("messageCount").GetInt32())
            .Should().Be((1, 7), "WhatsApp hesabın ilk etkin lisansında");
        (await GetJsonAsync(c, "/api/panel/whatsapp-templates")).GetProperty("paymentTemplate").GetString()
            .Should().Be(w1.PaymentTemplate);
        await GetJsonAsync(c, "/api/panel/whatsapp-approved-templates");
        factory.Catalog.SeenWabaIds.Should().Equal(w1.WabaId);
        await GetJsonAsync(c, "/api/panel/whatsapp-message-templates");
        factory.Catalog.SeenWabaIds.Should().Equal(w1.WabaId, w1.WabaId);

        // Gönderim L1'in hattından, L1'in sohbetine.
        using (var sent = await c.PostAsJsonAsync(
                   $"/api/panel/whatsapp-conversations/{w1.ConversationId}/send", new { text = "Merhaba" }))
        {
            sent.StatusCode.Should().Be(HttpStatusCode.OK, await sent.Content.ReadAsStringAsync());
            (await sent.Content.ReadFromJsonAsync<SendResponse>())!.Ok.Should().BeTrue();
        }
        factory.Sender.PhoneNumberIds.Should().Equal(w1.PhoneNumberId);

        // 2) L2 ve yabancı hesabın sohbeti: okuma, gönderim, okundu ve etiket yazmaları 404, yan etki yok.
        foreach (var other in new[] { w2, wf })
        {
            var basePath = $"/api/panel/whatsapp-conversations/{other.ConversationId}";
            await ExpectNotFoundAsync(await c.GetAsync($"{basePath}/messages"));
            await ExpectNotFoundAsync(await c.PostAsJsonAsync($"{basePath}/send", new { text = "Merhaba" }));
            await ExpectNotFoundAsync(await c.PostAsJsonAsync($"{basePath}/send-template",
                new { name = "hello_world", language = "tr" }));
            await ExpectNotFoundAsync(await c.PostAsync($"{basePath}/read", null));
            await ExpectNotFoundAsync(await c.PostAsync($"{basePath}/labels/{w1.LabelId}", null));
            await ExpectNotFoundAsync(await c.PostAsync(
                $"/api/panel/whatsapp-conversations/{w1.ConversationId}/labels/{other.LabelId}", null));
            using (var detach = await c.DeleteAsync($"{basePath}/labels/{other.LabelId}"))
                detach.StatusCode.Should().Be(HttpStatusCode.NoContent, "kaldırma idempotent, başka lisansa dokunmaz");
            await ExpectNotFoundAsync(await c.PatchAsJsonAsync($"/api/panel/whatsapp-labels/{other.LabelId}",
                new { name = "Değişti", color = WaLabelColors.Palette[1] }));
            await ExpectNotFoundAsync(await c.DeleteAsync($"/api/panel/whatsapp-labels/{other.LabelId}"));
            await ExpectNotFoundAsync(await c.PutAsJsonAsync(
                $"/api/panel/whatsapp-label-rules/{WaLabelEvent.PaymentApproved}", new { waLabelId = other.LabelId }));
        }
        factory.Sender.PhoneNumberIds.Should().Equal(new[] { w1.PhoneNumberId }, "başka hatta gönderim yok");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            foreach (var other in new[] { w2, wf })
            {
                (await db.WaConversations.AsNoTracking().SingleAsync(x => x.Id == other.ConversationId))
                    .UnreadCount.Should().Be(3, "başka lisansın rozeti sıfırlanmaz");
                (await db.WaConversationLabels.AsNoTracking().Where(x => x.ConversationId == other.ConversationId)
                    .Select(x => x.WaLabelId).ToListAsync()).Should().Equal(other.LabelId);
                (await db.WaLabels.AsNoTracking().SingleAsync(x => x.Id == other.LabelId)).Name
                    .Should().Be(other.LabelName);
                (await db.WaMessages.CountAsync(x => x.ConversationId == other.ConversationId)).Should().Be(1);
                (await db.WaLabelRules.AsNoTracking().Where(x => x.LicenseId == other.LicenseId)
                        .Select(x => new { x.EventKey, x.WaLabelId }).ToListAsync())
                    .Should().Equal(new[] { new { EventKey = WaLabelEvent.OrderReceived, WaLabelId = other.LabelId } },
                        "başka lisansın kuralına dokunulmaz, yeni kural eklenmez");
            }
            (await db.WaConversationLabels.CountAsync(x => x.ConversationId == w1.ConversationId))
                .Should().Be(1, "L1 sohbetine başka lisansın etiketi yapışmaz");
        }

        // 3) Ödeme açılınca önizleme yalnız ödeyen adı ve tutarla; kapanınca sonraki istekte yine null.
        await SetPermissionsAsync(owner, member.Id, PanelSection.WhatsApp, PanelSection.WhatsApp | PanelSection.Payments);
        var preview = (await GetJsonAsync(c, "/api/panel/whatsapp-conversations")).EnumerateArray().Single()
            .GetProperty("latestDekont");
        preview.GetProperty("payerName").GetString().Should().Be(w1.PayerName);
        preview.GetProperty("amount").GetDecimal().Should().Be(w1.Amount);
        foreach (var hidden in new[] { "paidAt", "referansNo", "parserConfidence" })
            preview.GetProperty(hidden).ValueKind.Should().Be(JsonValueKind.Null, $"{hidden} önizlemede yok");

        await SetPermissionsAsync(owner, member.Id, PanelSection.WhatsApp | PanelSection.Payments, PanelSection.WhatsApp);
        (await GetJsonAsync(c, "/api/panel/whatsapp-conversations")).EnumerateArray().Single()
            .GetProperty("latestDekont").ValueKind.Should().Be(JsonValueKind.Null, "ödeme kapandı");

        // Sahip X'teki tam özeti görür.
        var full = (await GetJsonAsync(owner, "/api/panel/whatsapp-conversations")).EnumerateArray().Single()
            .GetProperty("latestDekont");
        full.GetProperty("payerName").GetString().Should().Be(w1.PayerName);
        full.GetProperty("referansNo").GetString().Should().Be(w1.ReferansNo);
        full.GetProperty("parserConfidence").GetString().Should().Be("High");
        full.GetProperty("paidAt").ValueKind.Should().Be(JsonValueKind.String);

        // 4) Dokuz seçimle bile numara bağlama, okuma, ayar ve koparma yalnız sahipte.
        await SetPermissionsAsync(owner, member.Id, PanelSection.WhatsApp, PanelSection.All);
        foreach (var resp in new[]
                 {
                     await c.PostAsJsonAsync("/api/panel/whatsapp/account/embedded-signup",
                         new { code = "CODE_1", wabaId = "1001", phoneNumberId = "2002" }),
                     await c.GetAsync("/api/panel/whatsapp/account"),
                     await c.GetAsync("/api/panel/whatsapp/account/signup-config"),
                     await c.DeleteAsync("/api/panel/whatsapp/account"),
                 })
        {
            using (resp)
            {
                var raw = await resp.Content.ReadAsStringAsync();
                resp.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"{resp.RequestMessage?.RequestUri}: {raw}");
                JsonDocument.Parse(raw).RootElement.GetProperty("title").GetString()
                    .Should().Be(PanelAccessFilter.OwnerOnlyTitle);
            }
        }
        factory.Onboarding.Calls.Should().Be(0, "elemanın isteği Meta'ya hiç gitmez");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
            (await db.WhatsAppAccounts.AsNoTracking().SingleAsync(a => a.LicenseId == l1)).Status
                .Should().Be("active", "koparma denemesi hesabı değiştirmez");
        }
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed record Member(Guid Id, HttpClient Client);
    private sealed record OperatorBody(Guid Id);
    private sealed record LoginBody(string Token);

    private sealed record WaSeed(
        Guid LicenseId, Guid ConversationId, Guid MessageId, Guid LabelId, string LabelName,
        string WabaId, string PhoneNumberId, string PaymentTemplate,
        string PayerName, decimal Amount, string ReferansNo);

    /// <summary>Dış uçları kaydeden çiftlerle ve kutucuklu lisansın panel eşiğiyle kurulan fabrika.</summary>
    private sealed class WaAccessFactory : OperatorPanelApiFactory
    {
        public RecordingSender Sender { get; } = new();
        public RecordingCatalog Catalog { get; } = new();
        public CountingOnboarding Onboarding { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(s =>
            {
                s.AddSingleton<IWhatsAppSender>(Sender);
                s.AddSingleton<IWhatsAppTemplateCatalog>(Catalog);
                s.AddSingleton<IWhatsAppOnboardingClient>(Onboarding);
            });
        }
    }

    private sealed class RecordingSender : IWhatsAppSender
    {
        private readonly List<string> _phoneNumberIds = [];

        public IReadOnlyList<string> PhoneNumberIds
        {
            get { lock (_phoneNumberIds) return _phoneNumberIds.ToList(); }
        }

        public Task<WhatsAppSendResult> SendTextAsync(
            WhatsAppSendContext ctx, string toPhoneE164, string text, CancellationToken ct = default) => Record(ctx);

        public Task<WhatsAppSendResult> SendTemplateAsync(
            WhatsAppSendContext ctx, string toPhoneE164, WhatsAppTemplate template, CancellationToken ct = default)
            => Record(ctx);

        private Task<WhatsAppSendResult> Record(WhatsAppSendContext ctx)
        {
            lock (_phoneNumberIds) _phoneNumberIds.Add(ctx.PhoneNumberId);
            return Task.FromResult(WhatsAppSendResult.Success($"wamid.{Guid.NewGuid():N}"));
        }
    }

    private sealed class RecordingCatalog : IWhatsAppTemplateCatalog
    {
        private readonly List<string> _wabaIds = [];

        public IReadOnlyList<string> SeenWabaIds
        {
            get { lock (_wabaIds) return _wabaIds.ToList(); }
        }

        public Task<GraphResult<IReadOnlyList<WabaTemplate>>> ListApprovedAsync(
            string wabaId, string businessToken, CancellationToken ct) => List(wabaId);

        public Task<GraphResult<IReadOnlyList<WabaTemplate>>> ListAllAsync(
            string wabaId, string businessToken, CancellationToken ct) => List(wabaId);

        private Task<GraphResult<IReadOnlyList<WabaTemplate>>> List(string wabaId)
        {
            lock (_wabaIds) _wabaIds.Add(wabaId);
            return Task.FromResult(GraphResult<IReadOnlyList<WabaTemplate>>.Success([]));
        }

        public Task<GraphResult<WhatsAppTemplateCreated>> CreateAsync(
            string wabaId, string businessToken, string name, string category, string language,
            WhatsAppTemplateDraft draft, CancellationToken ct) =>
            throw new NotSupportedException("Bu test yalnız listeyi kullanıyor.");

        public Task<GraphResult<bool>> UpdateAsync(
            string templateId, string businessToken, WhatsAppTemplateDraft draft, CancellationToken ct) =>
            throw new NotSupportedException("Bu test yalnız listeyi kullanıyor.");

        public Task<GraphResult<bool>> DeleteAsync(
            string wabaId, string businessToken, string templateId, string name, CancellationToken ct) =>
            throw new NotSupportedException("Bu test yalnız listeyi kullanıyor.");
    }

    /// <summary>Numara bağlama Graph istemcisi; her çağrıyı sayar ve başarısız döner.</summary>
    private sealed class CountingOnboarding : IWhatsAppOnboardingClient
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        private Task<GraphResult<T>> Fail<T>()
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(GraphResult<T>.Failure("test", "Bu testte Meta çağrısı beklenmiyor."));
        }

        public Task<GraphResult<string>> ExchangeCodeAsync(string code, CancellationToken ct) => Fail<string>();
        public Task<GraphResult<bool>> SubscribeAppAsync(string wabaId, string businessToken, CancellationToken ct)
            => Fail<bool>();
        public Task<GraphResult<bool>> UnsubscribeAppAsync(string wabaId, string businessToken, CancellationToken ct)
            => Fail<bool>();
        public Task<GraphResult<WhatsAppPhoneNumberInfo>> ReadPhoneNumberAsync(
            string wabaId, string phoneNumberId, string businessToken, CancellationToken ct)
            => Fail<WhatsAppPhoneNumberInfo>();
        public Task<GraphResult<bool>> RegisterPhoneNumberAsync(
            string phoneNumberId, string pin, string businessToken, CancellationToken ct) => Fail<bool>();
        public Task<GraphResult<string>> SyncSmbAppDataAsync(
            string phoneNumberId, string syncType, string businessToken, CancellationToken ct) => Fail<string>();
    }

    private static async Task<Guid> AddWaLicenseAsync(ApiFactory factory, Guid customerId, DateTimeOffset issuedAt)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var license = new License
        {
            Id = Guid.NewGuid(), CustomerId = customerId, LicenseKey = $"key-{Guid.NewGuid():N}",
            SkuCode = "STD", ActivationSlots = 1, IssuedAt = issuedAt, ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return license.Id;
    }

    /// <summary>
    /// Lisansa bağlı WhatsApp hesabı, penceresi açık bir sohbet (3 okunmamış), ayrıştırılmış dekontlu tek gelen mesaj,
    /// sohbete yapışık bir etiket ve ödeme şablonu. Kimlikler ve metinler her lisansta ayrı üretilir.
    /// </summary>
    private static async Task<WaSeed> SeedWhatsAppAsync(ApiFactory factory, Guid licenseId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LicenseDbContext>();
        var accounts = scope.ServiceProvider.GetRequiredService<WhatsAppAccountService>();
        var now = DateTimeOffset.UtcNow;
        var hex = Guid.NewGuid().ToString("N");

        var seed = new WaSeed(
            licenseId, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), $"etiket-{hex[..8]}",
            $"WABA_{hex[..10]}", $"PNID_{hex[..10]}", $"ödeme şablonu {hex[..8]}",
            $"ÖDEYEN {hex[..8].ToUpperInvariant()}", 1250.50m, $"REF{hex[..12]}");

        db.WhatsAppAccounts.Add(new WhatsAppAccount
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, WabaId = seed.WabaId, PhoneNumberId = seed.PhoneNumberId,
            DisplayPhoneNumber = TestPhone.NewE164(), AccessTokenProtected = accounts.ProtectToken($"tok-{hex}"),
            Status = "active", ConnectedAt = now,
        });
        db.WaConversations.Add(new WaConversation
        {
            Id = seed.ConversationId, LicenseId = licenseId, CustomerPhone = TestPhone.NewE164()[1..],
            PhoneNumberId = seed.PhoneNumberId, ProfileName = "Müşteri", Status = "open", UnreadCount = 3,
            LastMessageAt = now.AddMinutes(-5), LastInboundAt = now.AddMinutes(-5), CreatedAt = now.AddDays(-1),
        });
        db.WaMessages.Add(new WaMessage
        {
            Id = seed.MessageId, ConversationId = seed.ConversationId, LicenseId = licenseId,
            WamId = $"wamid.{hex}", Direction = "in", Type = "document", Status = "received",
            Timestamp = now.AddMinutes(-5), CreatedAt = now.AddMinutes(-5),
        });
        db.WaDekontExtractions.Add(new WaDekontExtraction
        {
            WaMessageId = seed.MessageId, LicenseId = licenseId, PayerName = seed.PayerName, Amount = seed.Amount,
            PaidAt = now.AddMinutes(-6), ReferansNo = seed.ReferansNo, PdfHash = $"h{hex}",
            ParserConfidence = "High", CreatedAt = now.AddMinutes(-5),
        });
        db.WaLabels.Add(new WaLabel
        {
            Id = seed.LabelId, LicenseId = licenseId, Name = seed.LabelName, Color = WaLabelColors.Palette[0],
            CreatedAt = now,
        });
        db.WaConversationLabels.Add(new WaConversationLabel
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, ConversationId = seed.ConversationId,
            WaLabelId = seed.LabelId, Source = "manual", CreatedAt = now,
        });
        db.WhatsAppTemplateSettings.Add(new WhatsAppTemplateSettings
        {
            Id = Guid.NewGuid(), LicenseId = licenseId, PaymentTemplate = seed.PaymentTemplate,
            ShippingWonTemplate = $"kargo şablonu {hex[..8]}", UpdatedAt = now,
        });
        await db.SaveChangesAsync();
        return seed;
    }

    /// <summary>Davetle açık seçim: bağlı lisansın kutucukları açılır, eleman güncel panel başlığıyla giriş yapar.</summary>
    private static async Task<Member> InviteAsync(ApiFactory factory, HttpClient owner, PanelSection sections)
    {
        var email = $"{Guid.NewGuid():N}@example.test";
        var password = $"pwd-{Guid.NewGuid():N}";
        using var invite = await owner.PostAsJsonAsync("/api/panel/operators",
            new { email, name = "Ekip", password, role = OperatorRoles.Staff, permissions = PanelSections.Keys(sections) });
        var raw = await invite.Content.ReadAsStringAsync();
        invite.StatusCode.Should().Be(HttpStatusCode.Created, raw);
        var id = JsonSerializer.Deserialize<OperatorBody>(raw, Web)!.Id;

        var client = factory.CreateClient().WithCurrentPanel();
        using var login = await client.PostAsJsonAsync("/api/v1/auth/operator-login", new { email, password });
        login.StatusCode.Should().Be(HttpStatusCode.OK, await login.Content.ReadAsStringAsync());
        var token = (await login.Content.ReadFromJsonAsync<LoginBody>(Web))!.Token;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return new Member(id, client);
    }

    private static async Task SetPermissionsAsync(
        HttpClient owner, Guid operatorId, PanelSection expected, PanelSection permissions)
    {
        using var resp = await owner.PutAsJsonAsync($"/api/panel/operators/{operatorId}/permissions", new
        {
            permissions = PanelSections.Keys(permissions),
            expectedPermissions = PanelSections.Keys(expected),
        });
        resp.StatusCode.Should().Be(HttpStatusCode.OK, await resp.Content.ReadAsStringAsync());
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string path)
    {
        using var resp = await client.GetAsync(path);
        var raw = await resp.Content.ReadAsStringAsync();
        resp.StatusCode.Should().Be(HttpStatusCode.OK, $"{path}: {raw}");
        return JsonSerializer.Deserialize<JsonElement>(raw, Web);
    }

    private static async Task ExpectNotFoundAsync(HttpResponseMessage resp)
    {
        using (resp)
            resp.StatusCode.Should().Be(HttpStatusCode.NotFound,
                $"{resp.RequestMessage?.Method} {resp.RequestMessage?.RequestUri}: {await resp.Content.ReadAsStringAsync()}");
    }
}
