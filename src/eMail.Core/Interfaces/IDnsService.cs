namespace eMail.Core.Interfaces;

public record MxRecord(string Host, int Preference);

public record DnsVerificationResult(
    bool MxValid,
    bool SpfValid,
    bool DkimValid,
    bool DmarcValid,
    List<string> Issues);

public interface IDnsService
{
    Task<List<MxRecord>> ResolveMxAsync(string domain, CancellationToken ct = default);
    Task<DnsVerificationResult> VerifyDomainDnsAsync(string domain, string expectedIp, string dkimSelector, string dkimPublicKey, CancellationToken ct = default);
    Task<bool> CheckSpfAsync(string domain, string senderIp, CancellationToken ct = default);
    Task<string?> LookupDkimAsync(string domain, string selector, CancellationToken ct = default);
    Task<string?> LookupDmarcAsync(string domain, CancellationToken ct = default);
}
