using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace OrderDeck.App.ViewModels;

// ─── Basılmamış yayın dışı etiketler (plan 2026-12-18 W04; tasarım §6 "Masaüstü ekranları") ─────────────────
//
// Yayın dışı satış sunucunun günlük oturumuna yazılır ve akışla her bilgisayara iner; hiçbir bilgisayarın canlı yayını
// değildir, kuyruğa kendiliğinden girmez. Sağ paneldeki "Yayın dışı (N)" düğmesi basılmamış satırları sayar (sıfırda
// gizli); sayaç açılışta, her akış uygulamasından, baskıdan, kuyruktan çıkarmadan, kuyruğa eklemeden, yayın başlarken,
// müşteri kartı kapanınca ve kartın her komut yazımında (satış ve iptal komut yanıtıyla yazılır, akış olayı üretmez;
// ILabelEditor.CommandLabelsWritten — kart müşteri aramasından ya da kara listeden açılmış olsa da) tazelenir.
// Düğme listeyi çekmecede açar; canlı yayın sürerken pencere açılmaz (yalnız sayaç), açıkken yayın başlarsa kapanır;
// yazma yetkisi yokken düğme pasiftir.
// Liste seçilenleri bugünkü AppendToQueue ile kuyruğa alır, kimlikle tekilleştirir; canlı yayının kuyruk satırlarına
// dokunulmaz. Listeden alınmış satır "Seçilenleri Sil" (Delete) ve "Hepsini Temizle" ile yalnız kuyruktan çıkar, listeye
// döner (PM kararı, m1): satış iptal edilmez, komut gitmez. Yayın dışı satışın iptali müşteri kartının "İptal et"indedir.
// Basım kuyruğun bugünkü yolundan geçer: baskı öncesi tur, MarkPrintedAsync ile mark-printed komutu, sunucunun
// alreadyPrinted[]'i için bugünkü "kâğıtları imha et" şeridi. Başka bilgisayarda basılan ya da iptal edilen satır akış
// inince listeden ve (buradan eklendiyse) kuyruktan düşer.
public sealed partial class MainShellViewModel
{
    /// <summary>Sağ paneldeki "Yayın dışı (N)" düğmesinin sayısı: basılmamış yayın dışı etiketler
    /// (<c>LabelRepository.CountUnprintedOffBroadcast</c>).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOffBroadcastUnprinted))]
    private int _offBroadcastUnprintedCount;

    /// <summary>Düğme yalnız basılmamış yayın dışı etiket varken görünür.</summary>
    public bool HasOffBroadcastUnprinted => OffBroadcastUnprintedCount > 0;

    /// <summary>Açık "Basılmamış yayın dışı etiketler" listesi; kapalıyken null.</summary>
    internal OffBroadcastLabelsViewModel? OffBroadcastLabels { get; private set; }

    /// <summary>Listeden kuyruğa alınmış satırlar: başka yerde basılır ya da iptal edilirse akışla kuyruktan düşerler.
    /// Kuyruktan başka yolla çıkanlar her tazelemede ayıklanır.</summary>
    private readonly HashSet<string> _offBroadcastQueued = new(StringComparer.Ordinal);

    /// <summary>Canlı yayın sürerken pencere açılmaz (yalnız sayaç); yazma yetkisi yokken düğme pasif.</summary>
    private bool CanOpenOffBroadcastLabels() => CanWrite() && !IsStreamActive;

    [RelayCommand(CanExecute = nameof(CanOpenOffBroadcastLabels))]
    private async Task OpenOffBroadcastLabelsAsync()
    {
        if (_drawers is null || OffBroadcastLabels is not null || !CanOpenOffBroadcastLabels()) return;
        var list = new OffBroadcastLabelsViewModel(_labelRepo.GetUnprintedOffBroadcast,
            sessionId => _sessions.GetById(sessionId)?.OffBroadcastDay,
            id => PrintQueue.Any(r => string.Equals(r.Id, id, StringComparison.Ordinal)),
            EnqueueOffBroadcastLabels);
        list.Load();
        OffBroadcastLabels = list;
        try
        {
            await _drawers.ShowAsync("Basılmamış yayın dışı etiketler",
                drawer => Views.Drawers.OffBroadcastLabelsDrawer.Create(drawer, list));
        }
        finally
        {
            if (ReferenceEquals(OffBroadcastLabels, list)) OffBroadcastLabels = null;
        }
    }

    /// <summary>
    /// Verilen yayın dışı etiketleri yazdırma kuyruğunun sonuna ekler (<see cref="AppendToQueue"/>). Kimlikle
    /// tekilleşir: aynı kimlik iki kez verilse de, satır zaten kuyruktaysa da bir kez. Yalnız şu an basılmamış yayın
    /// dışı satırlar eklenir (veritabanından, liste sırasıyla); canlı yayının ve yayın oturumlarının satırları eklenmez.
    /// Eklenen satır sayısını döner.
    /// </summary>
    public int EnqueueOffBroadcastLabels(IReadOnlyList<string> labelIds)
    {
        if (_disposed || !CanWrite() || labelIds.Count == 0) return 0;
        var queued = PrintQueue.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        var wanted = labelIds.Where(id => !queued.Contains(id)).ToHashSet(StringComparer.Ordinal);
        if (wanted.Count == 0) return 0;
        var labels = _labelRepo.GetUnprintedOffBroadcast().Where(l => wanted.Contains(l.Id)).ToList();
        AppendToQueue(labels);
        _offBroadcastQueued.UnionWith(labels.Select(l => l.Id));
        _log.LogInformation("Yayın dışı etiketler kuyruğa eklendi: {Added} (istenen {Asked})", labels.Count, wanted.Count);
        RefreshOffBroadcastLabels();
        return labels.Count;
    }

    /// <summary>Kuyruktan çıkarılacak kimliklerden yayın dışı listesinden alınmış olanlar (m1): iptal edilmez, listeye
    /// döner.</summary>
    private HashSet<string> OffBroadcastQueuedAmong(IEnumerable<string> ids) =>
        ids.Where(_offBroadcastQueued.Contains).ToHashSet(StringComparer.Ordinal);

    /// <summary>Yayın dışı listesinden alınmış satırları yalnız kuyruktan çıkarır (m1): satış, stok ve sunucu
    /// değişmez; satır "Yayın dışı" listesinde yeniden seçilebilir.</summary>
    private void ReturnOffBroadcastRows(IReadOnlySet<string> ids)
    {
        if (ids.Count == 0) return;
        RemoveQueueRows(ids);
        _offBroadcastQueued.ExceptWith(ids);
        _log.LogInformation("Yayın dışı etiketler kuyruktan listeye döndü: {Count}", ids.Count);
    }

    /// <summary>Kartın komutu satırları yerele yazdı (M1; <see cref="Services.Sales.ILabelEditor.CommandLabelsWritten"/>):
    /// komutun iş parçacığından gelir, sayaç dispatcher'da tazelenir.</summary>
    private void OnCommandLabelsWritten(object? sender, EventArgs e)
    {
        void Apply()
        {
            if (!_disposed) RefreshOffBroadcastLabels();
        }

        if (_dispatcher.CheckAccess()) Apply();
        else _dispatcher.BeginInvoke(Apply);
    }

    /// <summary>Sayaç, açık liste ve listeden kuyruğa alınmış satırlar (UI iş parçacığında). Kuyruktaki yayın dışı satır
    /// artık basılabilir değilse (başka bilgisayarda basıldı ya da iptal edildi; baskının yeniden okuma kuralı) kuyruktan
    /// düşer. Hatası kabuğu düşürmez.</summary>
    private void RefreshOffBroadcastLabels()
    {
        try
        {
            OffBroadcastUnprintedCount = _labelRepo.CountUnprintedOffBroadcast();
            _offBroadcastQueued.IntersectWith(PrintQueue.Select(r => r.Id));
            if (_offBroadcastQueued.Count > 0)
            {
                var printable = _labelRepo.GetPrintableByIds(_offBroadcastQueued.ToList())
                    .Select(l => l.Id).ToHashSet(StringComparer.Ordinal);
                var gone = _offBroadcastQueued.Where(id => !printable.Contains(id)).ToHashSet(StringComparer.Ordinal);
                if (gone.Count > 0)
                {
                    RemoveQueueRows(gone);
                    _offBroadcastQueued.ExceptWith(gone);
                }
            }
            OffBroadcastLabels?.Load();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Basılmamış yayın dışı etiketler tazelenemedi; sonraki tazelemede yeniden");
        }
    }
}
