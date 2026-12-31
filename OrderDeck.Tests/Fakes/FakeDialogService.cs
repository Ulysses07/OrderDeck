using System;
using System.Collections.Generic;
using OrderDeck.App.Services;
using OrderDeck.App.ViewModels;

namespace OrderDeck.Tests.Fakes;

public sealed class FakeDialogService : IDialogService
{
    public List<string> PhoneEntryShownFor { get; } = new();
    public List<string> ErrorsShown { get; } = new();
    public List<string> InfosShown { get; } = new();
    public Func<string, bool> PhoneEntryResult { get; set; } = _ => false;

    /// <summary>Başlıklı bildirimler: (başlık, mesaj, önem).</summary>
    public List<(string Title, string Message, DialogSeverity Severity)> Shown { get; } = new();

    /// <summary>Sorulan onaylar: (başlık, mesaj).</summary>
    public List<(string Title, string Message)> Confirmations { get; } = new();

    /// <summary>Onayın cevabı. Varsayılan HAYIR: bir test farkında olmadan
    /// yıkıcı bir dala (yayını bitir, kuyruğu temizle, ban) girmesin.</summary>
    public Func<string, bool> ConfirmResult { get; set; } = _ => false;

    public Task<bool> ShowPhoneEntryAsync(string customerId)
    {
        PhoneEntryShownFor.Add(customerId);
        return Task.FromResult(PhoneEntryResult(customerId));
    }

    public void ShowError(string message) => ErrorsShown.Add(message);

    public void ShowInfo(string message) => InfosShown.Add(message);

    public void Show(string message, string title, DialogSeverity severity = DialogSeverity.Info)
        => Shown.Add((title, message, severity));

    public bool Confirm(string message, string title)
    {
        Confirmations.Add((title, message));
        return ConfirmResult(title);
    }

    /// <summary>Sorulan üç seçenekli onaylar: (başlık, mesaj).</summary>
    public List<(string Title, string Message)> ThreeWayConfirmations { get; } = new();

    /// <summary>Üç seçenekli onayın cevabı. Varsayılan VAZGEÇ (null):
    /// test farkında olmadan hiçbir dala girmesin.</summary>
    public Func<string, bool?> ThreeWayResult { get; set; } = _ => null;

    public bool? ConfirmYesNoCancel(string message, string title)
    {
        ThreeWayConfirmations.Add((title, message));
        return ThreeWayResult(title);
    }

    /// <summary>Çekmece onaylarının onay düğmesi yazıları, sırayla (ödeme soruları "Evet", Ayır onayı "Ayır" —
    /// spec 2026-10-11 §6.1-e).</summary>
    public List<string> ConfirmTexts { get; } = new();

    // Çekmece karşılıkları AYNI listelere yazar: bir çağrı yeri senkrondan
    // async'e geçtiğinde testinin assert'ini değiştirmek gerekmesin.
    public Task<bool> ConfirmAsync(string message, string title, string confirmText = "Evet")
    {
        ConfirmTexts.Add(confirmText);
        return Task.FromResult(Confirm(message, title));
    }

    public Task ShowAsync(string message, string title, DialogSeverity severity = DialogSeverity.Info)
    {
        Show(message, title, severity);
        return Task.CompletedTask;
    }

    /// <summary>Açılan birleştirme onayları, sırayla (spec 2026-12-21 §9.1).</summary>
    public List<MergeConfirmViewModel> MergeConfirmations { get; } = new();

    /// <summary>Birleştirme onayının cevabı. Varsayılan VAZGEÇ: test farkında olmadan müşteri birleştirmesin.</summary>
    public Func<MergeConfirmViewModel, bool> MergeConfirmResult { get; set; } = _ => false;

    public Task<bool> ConfirmMergeAsync(MergeConfirmViewModel vm)
    {
        MergeConfirmations.Add(vm);
        return Task.FromResult(MergeConfirmResult(vm));
    }
}
