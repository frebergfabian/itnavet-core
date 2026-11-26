using System.Globalization;
using System.Text.RegularExpressions;
using ITNavet.Core.Common;

namespace ITNavet.Core.Cases;

public sealed class BusinessOptions
{
    public const string Section = "Business";

    /// <summary>Verksamhetens tidszon för ÅÅMM i ärendenummer och för visning. Tider lagras alltid i UTC.</summary>
    public string TimeZone { get; set; } = "Europe/Stockholm";
}

/// <summary>Räknaren för perioden har nått 99999. Ingen wrap och ingen formatändring – ett kontrollerat fel.</summary>
public sealed class CaseNumberExhaustedException(string period)
    : DomainException($"Ärendenumren för perioden {period} är slut (99999). Kontakta systemförvaltningen.");

/// <summary>
/// Ärendenummer PREFIX-ÅÅMM-00000. Samma löpnummer gäller alla prefix, bolag och moduler inom
/// installationen för samma månad. Period och löpnummer lagras separat.
/// </summary>
public static partial class CaseNumbers
{
    public const int Max = 99999;

    public static string Period(DateTimeOffset utcNow, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(utcNow, zone).ToString("yyMM", CultureInfo.InvariantCulture);

    public static string Format(string prefix, string period, int sequence)
    {
        if (!PrefixPattern().IsMatch(prefix))
        {
            throw new ArgumentException("Ogiltigt prefix.", nameof(prefix));
        }

        if (sequence is < 1 or > Max)
        {
            throw new CaseNumberExhaustedException(period);
        }

        return $"{prefix}-{period}-{sequence.ToString("D5", CultureInfo.InvariantCulture)}";
    }

    public static bool IsValid(string caseNumber) => NumberPattern().IsMatch(caseNumber);

    [GeneratedRegex("^[A-Z]{2,6}$")]
    private static partial Regex PrefixPattern();

    [GeneratedRegex("^[A-Z]{2,6}-[0-9]{4}-[0-9]{5}$")]
    private static partial Regex NumberPattern();
}

public sealed record CaseStatusDef(string StatusKey, string Label, bool IsClosed, int SortOrder);

public sealed record CaseTransitionDef(string From, string To, bool RequiresResolution);

/// <summary>Ärendetypens livscykel som data. Moduler deklarerar den; Core tillämpar den.</summary>
public sealed record CaseTypeDefinition(
    string TypeKey,
    string Prefix,
    string Name,
    string? ModuleId,
    string ReadPermission,
    string CreatePermission,
    string UpdatePermission,
    string InitialStatus,
    IReadOnlyList<CaseStatusDef> Statuses,
    IReadOnlyList<CaseTransitionDef> Transitions)
{
    public IEnumerable<CaseTransitionDef> From(string status) => Transitions.Where(t => t.From == status);

    /// <summary>Prövar en statusövergång. Avslut kan kräva ett beslut/en lösning i text.</summary>
    public void ValidateTransition(string from, string to, string? resolution)
    {
        var transition = Transitions.FirstOrDefault(t => t.From == from && t.To == to)
            ?? throw ValidationException.For("status", $"Övergången från {from} till {to} är inte tillåten för ärendetypen.");
        if (transition.RequiresResolution && string.IsNullOrWhiteSpace(resolution))
        {
            throw ValidationException.For("resolution", "Ange hur ärendet avslutades.");
        }
    }
}
