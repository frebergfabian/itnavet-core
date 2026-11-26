using ITNavet.Infrastructure.Work;

namespace ITNavet.TestSupport;

/// <summary>Skanner för tester. Filer som innehåller EICAR-markören räknas som smittade.</summary>
public sealed class FakeScanner : IAttachmentScanner
{
    public bool Available { get; set; } = true;

    public int Calls { get; private set; }

    public async Task<ScanResult> ScanAsync(string path, CancellationToken ct)
    {
        Calls++;
        if (!Available)
        {
            return new ScanResult(ScanVerdict.Unavailable, "Testskannern är avstängd");
        }

        var text = await File.ReadAllTextAsync(path, ct);
        return text.Contains("EICAR-STANDARD-ANTIVIRUS-TEST-FILE", StringComparison.Ordinal)
            ? new ScanResult(ScanVerdict.Infected, "stream: Eicar-Test-Signature FOUND")
            : new ScanResult(ScanVerdict.Clean, "test: OK");
    }
}
