using System.Text.Json;
using FluentAssertions;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank.Shipping;

/// <summary>
/// Kargo kararının etkisi (<see cref="ShipmentDecisionEffects"/>; S3d planı Görev 2, Karar 17 b-c; soru 8 = 2): onay geri alınınca
/// adımın bir dosyadaki etkilerinin geri çevrilme planı (saf <see cref="ShipmentDecisionEffects.Plan"/>) ve olaydaki kaydın JSON'u.
/// Veritabanı yok. Anlar t0'dan saat olarak; etkiler yeniden eskiye verilir.
/// </summary>
public sealed class ShipmentDecisionEffectsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 5, 20, 0, 0, TimeSpan.FromHours(3));

    /// <summary>Geri çevirmenin anı (koşucunun <c>scope.Now</c>'u).</summary>
    private static readonly DateTimeOffset Now = T0.AddHours(6);

    private static readonly Guid File = Guid.NewGuid();

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Geri çevirme planı (Karar 17 b-c; ölçüt <c>Status</c> + <c>CommandedAt</c>):
    /// <list type="bullet">
    ///   <item>Pending→Held etkisi, dosya kararın bıraktığı hâlde (Held, <c>CommandedAt</c> = after) ⇒ <c>Restored</c>, yazılacak
    ///   (Pending, <c>HeldAt</c> boş, önceki <c>CommandedAt</c>); önceki <c>CommandedAt</c> boşsa geri çevirmenin anı (damga
    ///   düşmez).</item>
    ///   <item>Held→RecipientPays ⇒ <c>Restored</c>, (Held, <c>HeldAt</c> korunur). Yalnız <c>HeldAt</c> farklı (mod Off push'u
    ///   saniyeye yuvarlamış) ⇒ yine <c>Restored</c>: <c>HeldAt</c> ölçüt değildir.</item>
    ///   <item>Durum başka (<c>RecipientPays</c> etkisinde mod Off push'unun yazdığı Held; damgasız) ⇒ <c>Kept</c>; durum aynı,
    ///   <c>CommandedAt</c> farklı (yeniden "Beklet" ya da sonraki bağ) ⇒ <c>Kept</c>; kargolanmış ⇒ <c>Shipped</c>; hâl yok
    ///   (dosya bulunamadı ya da müşterisi çözülmedi) ⇒ <c>Kept</c>; üçünde de yazım yok.</item>
    ///   <item>Aynı adımın iki etkisi (t1 RecipientPays, t2 Hold) ⇒ önce t2 sonra t1 çözülür, dosya ilk önceki hâline döner. Aynı
    ///   adımın damga etkisi (sonraki <c>normal</c> kararının kendi bekletilmiş dosyasına bağı) zinciri sürdürür.</item>
    ///   <item>Zincir ortada kopuk (iki karar arasında başkasının bağı damgayı değiştirmiş) ⇒ yalnız yenisi çözülür, onun
    ///   <c>before</c>'u yazılır, kalan karar <c>Kept</c>.</item>
    ///   <item>Durumu değişmeyen etki (Held→Held, yalnız damga) ⇒ sonuç yok ama damga geri yazılır; etki yoksa ne sonuç ne
    ///   yazım.</item>
    /// </list>
    /// </summary>
    [Theory]
    [InlineData("Pending→Held, hâl kararınki")]
    [InlineData("önceki CommandedAt boş")]
    [InlineData("Held→RecipientPays")]
    [InlineData("yalnız HeldAt farklı")]
    [InlineData("durum başka")]
    [InlineData("durum aynı, CommandedAt farklı")]
    [InlineData("Shipped")]
    [InlineData("hâl yok")]
    [InlineData("aynı adımın iki etkisi")]
    [InlineData("damga etkisi zinciri sürdürür")]
    [InlineData("zincir ortada kopuk")]
    [InlineData("durumu değişmeyen etki")]
    [InlineData("etki yok")]
    public void Kararin_geri_alinmasi(string vaka)
    {
        var hold = Effect(State(ShipmentStatus.Pending, null, T(1)), State(ShipmentStatus.Held, T(2), T(2)));
        (ShipmentFileState? Current, ShipmentEffect[] NewestFirst, DecisionUndoOutcome? Outcome, ShipmentFileState? Write) c =
            vaka switch
            {
                "Pending→Held, hâl kararınki" => (State(ShipmentStatus.Held, T(2), T(2)), new[] { hold },
                    DecisionUndoOutcome.Restored, State(ShipmentStatus.Pending, null, T(1))),
                "önceki CommandedAt boş" => (State(ShipmentStatus.Held, T(2), T(2)),
                    new[] { Effect(State(ShipmentStatus.Pending, null, null), State(ShipmentStatus.Held, T(2), T(2))) },
                    DecisionUndoOutcome.Restored, State(ShipmentStatus.Pending, null, Now)),
                "Held→RecipientPays" => (State(ShipmentStatus.RecipientPays, T(0.5), T(2)),
                    new[] { Effect(State(ShipmentStatus.Held, T(0.5), T(1)), State(ShipmentStatus.RecipientPays, T(0.5), T(2))) },
                    DecisionUndoOutcome.Restored, State(ShipmentStatus.Held, T(0.5), T(1))),
                "yalnız HeldAt farklı" => (State(ShipmentStatus.Held, T(2), T(2)),
                    new[] { Effect(State(ShipmentStatus.Pending, null, T(1)), State(ShipmentStatus.Held, T(2).AddTicks(1_234_567), T(2))) },
                    DecisionUndoOutcome.Restored, State(ShipmentStatus.Pending, null, T(1))),
                "durum başka" => (State(ShipmentStatus.Held, T(3), T(2)),
                    new[] { Effect(State(ShipmentStatus.Pending, null, T(1)), State(ShipmentStatus.RecipientPays, null, T(2))) },
                    DecisionUndoOutcome.Kept, null),
                "durum aynı, CommandedAt farklı" => (State(ShipmentStatus.Held, T(2), T(3)), new[] { hold },
                    DecisionUndoOutcome.Kept, null),
                "Shipped" => (State(ShipmentStatus.Shipped, T(2), T(3)), new[] { hold }, DecisionUndoOutcome.Shipped, null),
                "hâl yok" => (null, new[] { hold }, DecisionUndoOutcome.Kept, null),
                "aynı adımın iki etkisi" => (State(ShipmentStatus.Held, T(2), T(2)),
                    new[]
                    {
                        Effect(State(ShipmentStatus.RecipientPays, null, T(1)), State(ShipmentStatus.Held, T(2), T(2))),
                        Effect(State(ShipmentStatus.Pending, null, T(0.5)), State(ShipmentStatus.RecipientPays, null, T(1))),
                    },
                    DecisionUndoOutcome.Restored, State(ShipmentStatus.Pending, null, T(0.5))),
                "damga etkisi zinciri sürdürür" => (State(ShipmentStatus.Held, T(2), T(3)),
                    new[] { Effect(State(ShipmentStatus.Held, T(2), T(2)), State(ShipmentStatus.Held, T(2), T(3))), hold },
                    DecisionUndoOutcome.Restored, State(ShipmentStatus.Pending, null, T(1))),
                "zincir ortada kopuk" => (State(ShipmentStatus.RecipientPays, T(2), T(3)),
                    new[] { Effect(State(ShipmentStatus.Held, T(2), T(2.5)), State(ShipmentStatus.RecipientPays, T(2), T(3))), hold },
                    DecisionUndoOutcome.Kept, State(ShipmentStatus.Held, T(2), T(2.5))),
                "durumu değişmeyen etki" => (State(ShipmentStatus.Held, T(0.5), T(2)),
                    new[] { Effect(State(ShipmentStatus.Held, T(0.5), T(1)), State(ShipmentStatus.Held, T(0.5), T(2))) },
                    null, State(ShipmentStatus.Held, T(0.5), T(1))),
                "etki yok" => (State(ShipmentStatus.Held, T(2), T(2)), Array.Empty<ShipmentEffect>(), null, null),
                _ => throw new ArgumentOutOfRangeException(nameof(vaka), vaka, null),
            };

        ShipmentDecisionEffects.Plan(File, c.Current, c.NewestFirst, Now)
            .Should().Be(new DecisionUndo(File, c.Outcome, c.Write), vaka);
    }

    /// <summary>
    /// Kayıt olay ayrıntısının <c>effects</c> alanıdır (Karar 17 a; Web seçenekleri): <c>[{id, before{status, heldAt,
    /// commandedAt}, after{…}}]</c>, durum küçük harf kod. 100 ns'lik anlar ve ofsetleri, boş anlar ve küçük harf durum gidip
    /// gelir. Boş liste kayıttır (dosya değişmeyen karar); <c>effects</c> anahtarı olmayan olay kayıtsızdır (yanlış). Bozuk kayıt
    /// (eksik hâl, bilinmeyen durum kodu, bozuk JSON) kayıtsız sayılmaz, <see cref="JsonException"/> atar: çağıran olay ve adım
    /// Id'siyle loglar (Görev 8).
    /// </summary>
    [Fact]
    public void Etki_JSONu_tam_hassasiyetle_gidip_gelir_anahtarsiz_olay_kayitsiz()
    {
        var at = new DateTimeOffset(2026, 12, 5, 21, 7, 13, TimeSpan.FromHours(3)).AddTicks(1_234_567);
        ShipmentEffect[] effects =
        [
            new(Guid.NewGuid(), State(ShipmentStatus.Pending, null, null), State(ShipmentStatus.RecipientPays, null, at)),
            new(Guid.NewGuid(), State(ShipmentStatus.Held, at.AddTicks(-7), at.AddTicks(-1)),
                State(ShipmentStatus.RecipientPays, at.AddTicks(-7), at.ToOffset(TimeSpan.Zero).AddTicks(1))),
        ];

        var json = JsonSerializer.Serialize(
            new { decision = "recipient-pays", effects = ShipmentDecisionEffects.ToDetails(effects) }, Web);

        json.Should().Contain($"\"id\":\"{effects[0].ShipmentId}\"")
            .And.Contain("\"status\":\"pending\"")
            .And.Contain("\"status\":\"held\"")
            .And.Contain("\"status\":\"recipientpays\"")
            .And.Contain("\"heldAt\":null");
        ShipmentDecisionEffects.TryRead(json, out var back).Should().BeTrue();
        back.Should().Equal(effects);
        back.SelectMany(Instants).Zip(effects.SelectMany(Instants))
            .Should().OnlyContain(p => Exact(p.First, p.Second), "100 ns'lik an ve ofseti aynen döner");

        ShipmentDecisionEffects.TryRead("""{"decision":"normal","effects":[]}""", out var none).Should().BeTrue("boş liste kayıttır");
        none.Should().BeEmpty();
        ShipmentDecisionEffects.TryRead("""{"decision":"hold","fee":80}""", out var missing)
            .Should().BeFalse("effects anahtarı yok: kayıtsız");
        missing.Should().BeEmpty();
        ShipmentDecisionEffects.TryRead(null, out _).Should().BeFalse();

        var id = Guid.NewGuid();
        foreach (var broken in new[]
                 {
                     "{",
                     $$$"""{"effects":[{"id":"{{{id}}}","before":{"status":"pending"}}]}""",
                     $$$"""{"effects":[{"id":"{{{id}}}","before":{"status":"lost"},"after":{"status":"held"}}]}""",
                 })
            FluentActions.Invoking(() => ShipmentDecisionEffects.TryRead(broken, out _))
                .Should().Throw<JsonException>(broken);
    }

    private static DateTimeOffset T(double hours) => T0.AddHours(hours);

    private static ShipmentFileState State(ShipmentStatus status, DateTimeOffset? heldAt, DateTimeOffset? commandedAt) =>
        new(status, heldAt, commandedAt);

    private static ShipmentEffect Effect(ShipmentFileState before, ShipmentFileState after) => new(File, before, after);

    private static IEnumerable<DateTimeOffset?> Instants(ShipmentEffect e) =>
        [e.Before.HeldAt, e.Before.CommandedAt, e.After.HeldAt, e.After.CommandedAt];

    /// <summary>An ve ofset aynı (<see cref="DateTimeOffset.EqualsExact"/>); <c>==</c> yalnız anı karşılaştırır.</summary>
    private static bool Exact(DateTimeOffset? a, DateTimeOffset? b) =>
        a is { } x ? b is { } y && x.EqualsExact(y) : b is null;
}
