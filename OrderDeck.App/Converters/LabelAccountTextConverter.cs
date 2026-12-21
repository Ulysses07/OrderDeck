using System;
using System.Globalization;
using System.Windows.Data;
using OrderDeck.App.Formatting;
using OrderDeck.Core.Storage.Repositories;

namespace OrderDeck.App.Converters;

/// <summary>Müşteri kartının etiket satırı → hesap metni ("Instagram @kullanici", "(silinmiş hesap)"; spec 2026-12-21 §6).
/// Kural <see cref="CustomerIdentityText.AccountText(CustomerLabelRow)"/>'tadır.</summary>
public sealed class LabelAccountTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is CustomerLabelRow row ? CustomerIdentityText.AccountText(row) : "";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
