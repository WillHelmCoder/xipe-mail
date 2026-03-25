using DnsClient;
using DnsClient.Protocol;
using eMail.Core.Interfaces;
using Microsoft.Extensions.Logging;
using DnsMxRecord = DnsClient.Protocol.MxRecord;

namespace eMail.Dns;

public class DnsService : IDnsService
{
    private readonly ILookupClient _dns;
    private readonly ILogger<DnsService> _logger;

    public DnsService(ILookupClient dns, ILogger<DnsService> logger)
    {
        _dns = dns;
        _logger = logger;
    }

    public async Task<List<Core.Interfaces.MxRecord>> ResolveMxAsync(string domain, CancellationToken ct = default)
    {
        try
        {
            var result = await _dns.QueryAsync(domain, QueryType.MX, cancellationToken: ct);
            return result.Answers
                .OfType<DnsMxRecord>()
                .OrderBy(mx => mx.Preference)
                .Select(mx => new Core.Interfaces.MxRecord(mx.Exchange.Value.TrimEnd('.'), mx.Preference))
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resolve MX for {Domain}", domain);
            return new List<Core.Interfaces.MxRecord>();
        }
    }

    public async Task<DnsVerificationResult> VerifyDomainDnsAsync(string domain, string expectedIp, string dkimSelector, string dkimPublicKey, CancellationToken ct = default)
    {
        var issues = new List<string>();

        // Check MX
        var mxRecords = await ResolveMxAsync(domain, ct);
        var mxValid = mxRecords.Count > 0;
        if (!mxValid) issues.Add($"No MX records found for {domain}");

        // Check SPF
        var spfValid = await CheckSpfAsync(domain, expectedIp, ct);
        if (!spfValid) issues.Add($"SPF record not found or doesn't include {expectedIp}");

        // Check DKIM
        var dkimRecord = await LookupDkimAsync(domain, dkimSelector, ct);
        var dkimValid = dkimRecord != null && dkimRecord.Contains(dkimPublicKey[..Math.Min(50, dkimPublicKey.Length)]);
        if (!dkimValid) issues.Add($"DKIM record not found at {dkimSelector}._domainkey.{domain}");

        // Check DMARC
        var dmarcRecord = await LookupDmarcAsync(domain, ct);
        var dmarcValid = dmarcRecord != null;
        if (!dmarcValid) issues.Add($"DMARC record not found at _dmarc.{domain}");

        return new DnsVerificationResult(mxValid, spfValid, dkimValid, dmarcValid, issues);
    }

    public async Task<bool> CheckSpfAsync(string domain, string senderIp, CancellationToken ct = default)
    {
        try
        {
            var result = await _dns.QueryAsync(domain, QueryType.TXT, cancellationToken: ct);
            var txtRecords = result.Answers.OfType<TxtRecord>();
            foreach (var txt in txtRecords)
            {
                var value = string.Join("", txt.Text);
                if (value.StartsWith("v=spf1") && value.Contains(senderIp))
                    return true;
            }
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SPF check failed for {Domain}", domain);
            return false;
        }
    }

    public async Task<string?> LookupDkimAsync(string domain, string selector, CancellationToken ct = default)
    {
        try
        {
            var dkimDomain = $"{selector}._domainkey.{domain}";
            var result = await _dns.QueryAsync(dkimDomain, QueryType.TXT, cancellationToken: ct);
            var txtRecords = result.Answers.OfType<TxtRecord>();
            foreach (var txt in txtRecords)
            {
                var value = string.Join("", txt.Text);
                if (value.Contains("v=DKIM1"))
                    return value;
            }
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "DKIM lookup failed for {Domain}", domain);
            return null;
        }
    }

    public async Task<string?> LookupDmarcAsync(string domain, CancellationToken ct = default)
    {
        try
        {
            var dmarcDomain = $"_dmarc.{domain}";
            var result = await _dns.QueryAsync(dmarcDomain, QueryType.TXT, cancellationToken: ct);
            var txtRecords = result.Answers.OfType<TxtRecord>();
            foreach (var txt in txtRecords)
            {
                var value = string.Join("", txt.Text);
                if (value.StartsWith("v=DMARC1"))
                    return value;
            }
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "DMARC lookup failed for {Domain}", domain);
            return null;
        }
    }
}
