using System.Globalization;
using System.Windows.Data;
using OrderDeck.App.ViewModels;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.App.Converters;

public sealed class BankTransferShipmentStatusConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [BankTransferItem row, BankTransferLane.Approved]
            ? BankTransferRevertViewModel.FormatShipmentStatus(row) ?? string.Empty
            : string.Empty;

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
