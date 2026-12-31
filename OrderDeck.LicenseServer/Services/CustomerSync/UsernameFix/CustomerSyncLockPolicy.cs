namespace OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;

/// <summary>
/// Senkron itişinin müşteri kilidi (spec 2026-12-22 §10 "Senkron itişi"). Açıkken (varsayılan) var olan asıl kayıtları
/// güncelleyen parti, güncellediği satırların kilidini (<c>SalesCommandLock.CustomerResource</c>) paylaşımlı kipte alır ve
/// partiyi kilit altında taze okumayla yeniden uygular; düzeltme aynı satırları özel kipte alır. Kapalı (<c>false</c>)
/// bugünkü yoldur: tek geçiş, açık işlem ve kilit yok. Yapılandırma anahtarı değildir, tek örnek (singleton) açık kurulur:
/// yalnız yük ölçümünün tabanı kapalı koşar, böylece ikinci geçişin maliyeti de ölçüme girer (spec §20).
/// </summary>
public sealed record CustomerSyncLockPolicy(bool Enabled = true);
