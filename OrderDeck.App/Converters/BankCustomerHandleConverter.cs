using System.Globalization;
using System.Windows.Data;
using OrderDeck.App.Formatting;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.App.Converters;

/// <summary>
/// Sunucudan gelen müşteri başvurusunun (<see cref="BankCustomerRef"/>) gösterim adı. Alan ortak sözleşmeye göre
/// handle taşır; eski sunucunun yolladığı YouTube kanal kimliği ekrana basılmaz
/// (<see cref="CustomerIdentityText.ServerHandle"/>). Müşteri ya da adı yoksa null döner: satır gizlenir.
/// </summary>
public sealed class BankCustomerHandleConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is BankCustomerRef customer
            ? CustomerIdentityText.ServerHandle(customer.Platform, customer.Username)
            : null;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
