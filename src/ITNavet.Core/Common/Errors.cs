namespace ITNavet.Core.Common;

/// <summary>Basklass för kontrollerade fel som blir ProblemDetails med rätt status, utan interna detaljer.</summary>
public abstract class DomainException(string message) : Exception(message);

/// <summary>Resursen finns inte – eller principalen får inte veta att den finns.</summary>
public sealed class NotFoundException(string message = "Resursen finns inte eller saknar åtkomst.") : DomainException(message);

public sealed class ForbiddenException(string message = "Åtgärden kräver behörighet som saknas.") : DomainException(message);

/// <summary>Åtgärden kräver förnyad inloggning (lösenord och engångskod) inom kort tid.</summary>
public sealed class ReauthenticationRequiredException() : DomainException("Bekräfta med lösenord och engångskod för att fortsätta.");

/// <summary>Någon annan har ändrat resursen sedan den lästes (optimistisk samtidighet).</summary>
public sealed class ConcurrencyException(string message = "Resursen har ändrats av någon annan. Läs in den igen.") : DomainException(message);

public sealed class PreconditionRequiredException() : DomainException("Ändringen kräver If-Match med resursens version.");

public sealed class ConflictException(string message) : DomainException(message);

public sealed class ValidationException(IReadOnlyDictionary<string, string[]> errors)
    : DomainException("Uppgifterna är inte giltiga.")
{
    public IReadOnlyDictionary<string, string[]> Errors { get; } = errors;

    public static ValidationException For(string field, string message) =>
        new(new Dictionary<string, string[]> { [field] = [message] });
}

public static class Guard
{
    public static string Text(string? value, string field, int max, bool required = true)
    {
        var v = value?.Trim() ?? "";
        if (required && v.Length == 0)
        {
            throw ValidationException.For(field, "Fältet måste fyllas i.");
        }

        if (v.Length > max)
        {
            throw ValidationException.For(field, $"Högst {max} tecken.");
        }

        return v;
    }

    public static string? OptionalText(string? value, string field, int max)
    {
        var v = Text(value, field, max, required: false);
        return v.Length == 0 ? null : v;
    }
}
