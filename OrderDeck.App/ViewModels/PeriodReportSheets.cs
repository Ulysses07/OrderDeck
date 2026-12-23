using System;
using System.Collections.Generic;
using System.Linq;
using ClosedXML.Excel;
using OrderDeck.App.Formatting;
using OrderDeck.Core.Sales;

namespace OrderDeck.App.ViewModels;

/// <summary>e-Fatura sayfasının ayardan ve ekrandan gelen sabitleri (<see cref="PeriodReportSheets.WriteInvoices"/>).
/// <see cref="StartNumber"/> null ya da önek boşsa fatura numarası yazılmaz; <see cref="DefaultTckn"/> TCKN'si
/// bilinmeyen bireysel alıcının değeri (boşsa hücre boş).</summary>
internal sealed record EInvoiceSheetOptions(
    string NumberPrefix,
    long? StartNumber,
    int NumberDigits,
    string DefaultTckn,
    string ItemName,
    decimal VatRate);

/// <summary>
/// Dönem Raporu Excel'inin iki sayfası (<see cref="PeriodReportViewModel"/>'den ayrı: bellekte test edilebilsin).
/// Şirket adına fatura (spec 2026-12-23 §8): alıcı sütunları <see cref="PeriodInvoiceRow"/>'un <c>Buyer*</c>
/// üyelerinden; Detay sayfasında bugünkü sütunlar yerinde, beş fatura sütunu sona.
/// </summary>
internal static class PeriodReportSheets
{
    /// <summary>
    /// Muhasebenin entegratöre yüklediği e-Arşiv şablonu. Sütun sırası ve
    /// başlıkları BİREBİR sabit — şablon sütun adına göre okunuyor, sıra veya
    /// yazım değişirse yükleme reddedilir. Doldurulmayan sütunlar (telefon,
    /// irsaliye, ÖTV vs.) örnekte de boş; başlıkları yine de yazılıyor ki
    /// dosya şablonla aynı şekle sahip olsun.
    /// </summary>
    public static void WriteInvoices(IXLWorksheet ws, IReadOnlyList<PeriodInvoiceRow> invoices, EInvoiceSheetOptions o)
    {
        for (int i = 0; i < EInvoiceTemplate.Headers.Length; i++)
            ws.Cell(1, i + 1).Value = EInvoiceTemplate.Headers[i];
        ws.Row(1).Style.Font.Bold = true;

        var prefix = o.NumberPrefix.Trim();

        int row = 2;
        int id = 1;
        foreach (var inv in invoices)
        {
            ws.Cell(row, EInvoiceTemplate.Id).Value = id;

            if (prefix.Length > 0 && o.StartNumber is long n)
                ws.Cell(row, EInvoiceTemplate.InvoiceNumber).Value =
                    prefix + (n + id - 1).ToString().PadLeft(o.NumberDigits, '0');

            ws.Cell(row, EInvoiceTemplate.InvoiceDate).Value = inv.IssuedAt.Date;
            ws.Cell(row, EInvoiceTemplate.InvoiceDate).Style.DateFormat.Format = "dd.MM.yyyy";
            ws.Cell(row, EInvoiceTemplate.InvoiceTime).Value = inv.IssuedAt.TimeOfDay;
            ws.Cell(row, EInvoiceTemplate.InvoiceTime).Style.DateFormat.Format = "h:mm:ss";

            ws.Cell(row, EInvoiceTemplate.InvoiceType).Value = "SATIS";
            ws.Cell(row, EInvoiceTemplate.InvoiceProfile).Value = "TEMELFATURA";
            ws.Cell(row, EInvoiceTemplate.CurrencyCode).Value = "TRY";

            // Vergi no ya da TCKN sayı olarak yazılıyor (örnek dosyada da öyle; TC kimlik numarası sıfırla başlayamaz).
            // 0 ile başlayan VKN ya da sayıya çevrilemeyen değer metin hücre ("@"): sayı baştaki sıfırı yutardı.
            var (taxId, asText) = inv.BuyerTaxIdCell(o.DefaultTckn);
            var taxIdCell = ws.Cell(row, EInvoiceTemplate.BuyerTckn);
            if (taxId.Length > 0)
            {
                if (asText)
                {
                    taxIdCell.Value = taxId;
                    taxIdCell.Style.NumberFormat.Format = "@";
                }
                else
                    taxIdCell.Value = long.Parse(taxId);
            }

            ws.Cell(row, EInvoiceTemplate.BuyerFirstName).Value = inv.BuyerFirstName;
            ws.Cell(row, EInvoiceTemplate.BuyerLastName).Value = inv.BuyerLastName;
            ws.Cell(row, EInvoiceTemplate.BuyerCountry).Value = "TÜRKİYE";
            // İl/ilçe yalnız 2026-08-03 sonrası kayıt formundan gelir; eski
            // müşterilerde boş kalır ve tüm adres "Alıcı Sokak"a yazılır.
            ws.Cell(row, EInvoiceTemplate.BuyerCity).Value = inv.BuyerCity;
            ws.Cell(row, EInvoiceTemplate.BuyerDistrict).Value = inv.BuyerDistrict;
            ws.Cell(row, EInvoiceTemplate.BuyerStreet).Value = inv.BuyerStreet;
            ws.Cell(row, EInvoiceTemplate.BuyerEmail).Value = inv.Email ?? "";
            // Bloğu olmayan satırda 35 bugünkü gibi hiç yazılmaz (boş metin hücre de değil).
            if (inv.Invoice is not null)
                ws.Cell(row, EInvoiceTemplate.BuyerTaxOffice).Value = inv.BuyerTaxOffice;
            ws.Cell(row, EInvoiceTemplate.DeliveryType).Value = "ELEKTRONİK";

            ws.Cell(row, EInvoiceTemplate.ItemName).Value = o.ItemName;
            ws.Cell(row, EInvoiceTemplate.Quantity).Value = 1;
            ws.Cell(row, EInvoiceTemplate.UnitCode).Value = "ADET";
            ws.Cell(row, EInvoiceTemplate.VatRate).Value = o.VatRate;
            ws.Cell(row, EInvoiceTemplate.TotalWithTax).Value = inv.TotalAmount;
            ws.Cell(row, EInvoiceTemplate.TotalWithTax).Style.NumberFormat.Format = "0.00";

            row++;
            id++;
        }
    }

    /// <summary>Operatörün kontrol ettiği okunabilir liste — dönemin tamamı
    /// için kişi bazlı. Faturaya girmeyenler de burada, "Eksik" işaretiyle.
    /// Bugünkü sütunlar yerinde; sonuna şirket adına fatura bloğunun beş sütunu: "Fatura Türü"
    /// (<see cref="InvoiceText.KindLabel"/>), "Firma Adı", "VKN/TCKN" (metin), "Vergi Dairesi", "e-Fatura Beyanı"
    /// ("Evet" / "Hayır"; bloğu olmayan kişide boş).</summary>
    public static void WriteDetail(IXLWorksheet ws, IReadOnlyList<PeriodCustomerRow> people, int invoiceCount,
        DateTime from, DateTime to)
    {
        ws.Cell(1, 1).Value = $"Dönem Raporu — {from:dd.MM.yyyy} / {to:dd.MM.yyyy}";
        ws.Cell(1, 1).Style.Font.Bold = true;

        ws.Cell(2, 1).Value = "Kişi";           ws.Cell(2, 2).Value = people.Count;
        ws.Cell(3, 1).Value = "Sipariş";        ws.Cell(3, 2).Value = people.Sum(p => p.OrderCount);
        ws.Cell(4, 1).Value = "Toplam tutar";   ws.Cell(4, 2).Value = people.Sum(p => p.TotalAmount);
        ws.Cell(4, 2).Style.NumberFormat.Format = "#,##0.00 \"TL\"";
        ws.Cell(5, 1).Value = "e-Fatura satırı"; ws.Cell(5, 2).Value = invoiceCount;

        int row = 7;
        string[] headers =
        {
            "#", "Ad Soyad", "TCKN", "Telefon", "Adres", "İl", "İlçe", "E-posta",
            "Platform / Kullanıcı", "Alışveriş Günü", "Sipariş Adedi",
            "Toplam Tutar (TL)", "Fatura Bilgisi",
            "Fatura Türü", "Firma Adı", "VKN/TCKN", "Vergi Dairesi", "e-Fatura Beyanı"
        };
        for (int i = 0; i < headers.Length; i++)
            ws.Cell(row, i + 1).Value = headers[i];
        ws.Range(row, 1, row, headers.Length).Style.Font.Bold = true;
        row++;

        int no = 1;
        foreach (var p in people)
        {
            ws.Cell(row, 1).Value = no++;
            ws.Cell(row, 2).Value = p.FullName ?? p.DisplayLabel;
            // TCKN/telefon metin olarak: 11 hane sayı olursa Excel bilimsel
            // gösterime çevirip baştaki sıfırı yutuyor.
            ws.Cell(row, 3).Value = p.Tckn ?? "";
            ws.Cell(row, 3).Style.NumberFormat.Format = "@";
            ws.Cell(row, 4).Value = p.Phone ?? "";
            ws.Cell(row, 4).Style.NumberFormat.Format = "@";
            ws.Cell(row, 5).Value = p.Address ?? "";
            ws.Cell(row, 6).Value = p.City ?? "";
            ws.Cell(row, 7).Value = p.District ?? "";
            ws.Cell(row, 8).Value = p.Email ?? "";
            ws.Cell(row, 9).Value = p.Accounts;
            ws.Cell(row, 10).Value = p.DayCount;
            ws.Cell(row, 11).Value = p.OrderCount;
            ws.Cell(row, 12).Value = p.TotalAmount;
            ws.Cell(row, 12).Style.NumberFormat.Format = "#,##0.00";
            ws.Cell(row, 13).Value = p.InvoiceStatusLabel;

            var invoice = p.Invoice;
            ws.Cell(row, 14).Value = InvoiceText.KindLabel(invoice);
            ws.Cell(row, 15).Value = invoice?.Title ?? "";
            // Vergi no metin: VKN 0 ile başlayabilir.
            ws.Cell(row, 16).Value = invoice?.TaxNumber ?? "";
            ws.Cell(row, 16).Style.NumberFormat.Format = "@";
            ws.Cell(row, 17).Value = invoice?.TaxOffice ?? "";
            // Müşterinin beyanı, GİB kaydı değil.
            ws.Cell(row, 18).Value = invoice is null ? "" : invoice.EInvoiceDeclared ? "Evet" : "Hayır";
            row++;
        }

        ws.Columns().AdjustToContents();
    }
}
