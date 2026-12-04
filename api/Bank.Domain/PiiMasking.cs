using System.Text.RegularExpressions;

namespace Bank.Domain;

public static partial class PiiMasking
{
    [GeneratedRegex("^[A-Z]{5}[0-9]{4}[A-Z]$")]
    private static partial Regex PanFormat();

    [GeneratedRegex("^[0-9]{12}$")]
    private static partial Regex AadhaarFormat();

    public static string NormalizePan(string value) => value.Trim().ToUpperInvariant();

    public static string NormalizeAadhaar(string value) => value.Replace("-", "").Replace(" ", "").Trim();

    public static bool IsValidPan(string normalized) => PanFormat().IsMatch(normalized);

    public static bool IsValidAadhaar(string normalized) => AadhaarFormat().IsMatch(normalized);

    /// <summary>ABCDE1234F becomes XXXXXX234F.</summary>
    public static string MaskPan(string pan) =>
        pan.Length < 4 ? "XXXXXXXXXX" : $"XXXXXX{pan[^4..]}";

    /// <summary>123412341234 becomes XXXX-XXXX-1234.</summary>
    public static string MaskAadhaar(string aadhaar) =>
        aadhaar.Length < 4 ? "XXXX-XXXX-XXXX" : $"XXXX-XXXX-{aadhaar[^4..]}";

    // Free text (ticket messages) can contain PII in any format, so these patterns are deliberately loose.
    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailInText();

    [GeneratedRegex(@"(?<![A-Za-z0-9])[A-Za-z]{5}[ -]?[0-9]{4}[ -]?[A-Za-z](?![A-Za-z0-9])")]
    private static partial Regex PanInText();

    [GeneratedRegex(@"(?<!\d)\d{4}[ -]?\d{4}[ -]?\d{4}(?!\d)")]
    private static partial Regex AadhaarInText();

    // Phone numbers in any grouping: 10–13 digits with optional spaces/dashes and a leading +,
    // e.g. 9876543210, +91 98765 43210, 098765-43210.
    [GeneratedRegex(@"(?<![\dA-Za-z+])\+?\d(?:[ -]?\d){9,12}(?![\dA-Za-z])")]
    private static partial Regex PhoneInText();

    /// <summary>
    /// Masks PAN, Aadhaar, email addresses and phone numbers in free text before it is sent to any AI provider.
    /// Order matters: Aadhaar (12 digits) is masked before phone numbers so it is not mistaken for one.
    /// </summary>
    public static string MaskFreeText(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var masked = EmailInText().Replace(text, "[email]");
        masked = AadhaarInText().Replace(masked, m => MaskAadhaar(Digits(m.Value)));
        masked = PanInText().Replace(masked, m => MaskPan(Alphanumeric(m.Value).ToUpperInvariant()));
        masked = PhoneInText().Replace(masked, m => Digits(m.Value).Length >= 10 ? "[phone]" : m.Value);
        return masked;
    }

    private static string Digits(string value) => new(value.Where(char.IsDigit).ToArray());
    private static string Alphanumeric(string value) => new(value.Where(char.IsLetterOrDigit).ToArray());
}
