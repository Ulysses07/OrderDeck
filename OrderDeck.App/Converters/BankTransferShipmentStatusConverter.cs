using System.Globalization;
using System.Windows.Data;
using OrderDeck.App.Formatting;
using OrderDeck.App.ViewModels;
using OrderDeck.Licensing.Api.Models;

namespace OrderDeck.App.Converters;

public sealed class BankTransferShipmentStatusConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values is not [BankTransferItem row, BankTransferLane lane]) return string.Empty;
        if (parameter is "Name")
        {
            var name = string.Format(culture, "Havale ayrıntısını aç · {0:N2} ₺ · {1:g}",
                row.Amount, row.OccurredAt.LocalDateTime);
            // Onaylı dekontun ödeme müşterisi bilinmiyorsa ilk öneri kararın hedefi sayılmaz.
            var (customer, label) = lane switch
            {
                BankTransferLane.Approved => (row.Customer, "Ödeme müşterisi"),
                BankTransferLane.Unmatched when row.ManualCustomer is not null => (row.ManualCustomer, "Elle eşlenen müşteri"),
                _ => (row.Proposal, "Önerilen müşteri")
            };
            if (customer is null || (string.IsNullOrWhiteSpace(customer.Username) && string.IsNullOrWhiteSpace(customer.Platform)))
                return name;
            name += $" · {label}";
            // Sunucunun gösterim alanı (handle); eski sunucunun yolladığı YouTube kanal kimliği okunmaz.
            var handle = CustomerIdentityText.ServerHandle(customer.Platform, customer.Username);
            if (!string.IsNullOrWhiteSpace(handle)) name += $" · {handle}";
            if (!string.IsNullOrWhiteSpace(customer.Platform)) name += $" · {customer.Platform}";
            return name;
        }
        if (parameter is "Times")
        {
            var occurred = row.OccurredAt.LocalDateTime.ToString("g", culture);
            if (lane != BankTransferLane.Approved) return occurred;

            var lines = new List<string>();
            if (row.TransactionDeleted)
            {
                lines.Add("Banka hareketi silindi");
                lines.Add($"Ödeme zamanı · {occurred}");
            }
            else
                lines.Add($"Hareket zamanı · {occurred}");
            if (row.DecidedAt is { } at)
                lines.Add($"Onay zamanı · {at.LocalDateTime.ToString("g", culture)}");
            var approval = string.Join(" · ", new[]
            {
                BankTransferRevertViewModel.FormatApprovalSource(row.ApprovalSource),
                BankTransferRevertViewModel.FormatApprovedBy(row.ApprovedBy)
            }.OfType<string>());
            if (approval.Length > 0) lines.Add(approval);
            return string.Join(Environment.NewLine, lines);
        }
        if (lane != BankTransferLane.Approved) return string.Empty;
        return (parameter is "Difference"
            ? BankTransferRevertViewModel.FormatShipmentDifference(row)
            : BankTransferRevertViewModel.FormatShipmentStatus(row)) ?? string.Empty;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
