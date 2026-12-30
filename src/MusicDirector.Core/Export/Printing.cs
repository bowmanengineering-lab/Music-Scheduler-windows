namespace MusicDirector.Core.Export;

public sealed record PrinterInfo(string Name, bool IsDefault);

public sealed record PrintRequest(string PrinterName, int Copies, bool Landscape, PrintJob Job);

/// <summary>The outcome of a print: Message says what went wrong in words the operator can act on ("" when Ok).</summary>
public sealed record PrintResult(bool Ok, string Message);

/// <summary>Sends logs to a physical printer. Never throws: a printer that is offline, missing or failing comes back as a PrintResult.</summary>
public interface IPrintService
{
    IReadOnlyList<PrinterInfo> ListPrinters();
    Task<PrintResult> PrintAsync(PrintRequest request, CancellationToken ct = default);
}

/// <summary>The printer list in the dialog and the choice remembered between runs (pure, so it is testable without a printer).</summary>
public static class PrinterChoice
{
    public const int MaxCopies = 9;

    /// <summary>The system default first, then the others by name; duplicates and blank names dropped.</summary>
    public static List<PrinterInfo> Order(IEnumerable<string> names, string? defaultName)
    {
        var list = names.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var def = list.FirstOrDefault(n => string.Equals(n, defaultName, StringComparison.OrdinalIgnoreCase));
        return list.Where(n => n != def).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).Prepend(def!).Where(n => n is not null)
            .Select(n => new PrinterInfo(n, n == def)).ToList();
    }

    /// <summary>The remembered printer if it is still installed, else the system default, else the first one; null when there are none.</summary>
    public static PrinterInfo? Resolve(string? saved, IReadOnlyList<PrinterInfo> printers)
    {
        if (printers.Count == 0) return null;
        return printers.FirstOrDefault(p => !string.IsNullOrEmpty(saved) && string.Equals(p.Name, saved, StringComparison.OrdinalIgnoreCase))
            ?? printers.FirstOrDefault(p => p.IsDefault) ?? printers[0];
    }

    public static string Display(PrinterInfo p) => p.IsDefault ? p.Name + " (default)" : p.Name;

    public static int ClampCopies(int copies) => Math.Clamp(copies, 1, MaxCopies);
}
