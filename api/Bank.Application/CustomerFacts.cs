using System.Text;
using System.Text.RegularExpressions;
using Bank.Domain;
using Microsoft.EntityFrameworkCore;

namespace Bank.Application;

/// <summary>
/// The one place that decides which account facts an AI model may see about a customer:
/// application status, the officer's reasons, salary slip and KYC document status.
/// Ids are loaded for server-side use only; <see cref="AppendAccount"/> never writes them.
/// </summary>
public static class CustomerFacts
{
    private const int MaxReasonChars = 300;
    private static readonly string[] KycTypes = ["Pan", "Aadhaar", "AddressProof"];

    /// <param name="linkedApplicationId">Application the conversation is about, marked in the output; null if none.</param>
    public static async Task<(IReadOnlyList<ApplicationFact> Applications, IReadOnlyList<KycFact> Kyc)> LoadAsync(
        IAppDb db, Guid customerId, Guid? linkedApplicationId, CancellationToken ct)
    {
        var apps = await db.Applications.AsNoTracking()
            .Where(a => a.CustomerId == customerId)
            .OrderByDescending(a => a.CreatedAt)
            .Select(a => new { a.Id, Product = a.Product!.Name, a.Product.Code, a.Status, a.RejectionCategory, a.RejectionReason, a.CreatedAt })
            .ToListAsync(ct);
        var appIds = apps.Select(a => a.Id).ToList();

        // The officer's reason for "action required" lives in the status history; the latest one counts.
        var actionReasons = (await db.ApplicationStatusHistory.AsNoTracking()
                .Where(h => appIds.Contains(h.ApplicationId) && h.ToStatus == ApplicationStatus.ActionRequired)
                .Select(h => new { h.ApplicationId, h.Reason, h.At })
                .ToListAsync(ct))
            .GroupBy(h => h.ApplicationId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(h => h.At).First().Reason);

        // Customer KYC and loan salary slips. One row per kind is enforced by a unique index;
        // the newest is picked anyway in case that ever changes.
        var documents = (await db.KycDocuments.AsNoTracking()
                .Where(d => d.CustomerId == customerId)
                .Select(d => new { d.ApplicationId, d.Type, d.Status, d.RejectReason, d.UploadedAt })
                .ToListAsync(ct))
            .GroupBy(d => (d.ApplicationId, d.Type))
            .Select(g => g.OrderByDescending(d => d.UploadedAt).First())
            .ToList();

        var kyc = documents.Where(d => d.ApplicationId is null)
            .Select(d => new KycFact(d.Type.ToString(), d.Status.ToString(), Rejected(d.Status, d.RejectReason)))
            .ToList();
        var applications = apps.Select(a =>
        {
            string? reason = a.Status switch
            {
                ApplicationStatus.Rejected => a.RejectionCategory is { } c ? $"{c}: {a.RejectionReason}" : a.RejectionReason,
                ApplicationStatus.ActionRequired => actionReasons.GetValueOrDefault(a.Id),
                _ => null,
            };
            string? slip = null;
            if (a.Code == ProductCodes.Loan)
            {
                var doc = documents.FirstOrDefault(d => d.ApplicationId == a.Id && d.Type == KycDocumentType.SalarySlip);
                slip = doc is null ? "not uploaded" : Words(doc.Status.ToString());
                if (Rejected(doc?.Status, doc?.RejectReason) is { } why) slip += $" (reason: {Clip(why)})";
            }
            return new ApplicationFact(a.Product, a.Status.ToString(), a.CreatedAt, a.Id == linkedApplicationId,
                string.IsNullOrWhiteSpace(reason) ? null : Clip(reason), slip, a.Id, a.Code);
        }).ToList();

        return (applications, kyc);
    }

    /// <summary>Writes the applications and KYC sections. Not masked: callers mask the whole text once.</summary>
    /// <param name="linkedMarker">Appended to the linked application's line, e.g. " [this ticket is about it]".</param>
    public static void AppendAccount(StringBuilder sb, IReadOnlyList<ApplicationFact> applications, IReadOnlyList<KycFact> kyc, string linkedMarker)
    {
        sb.AppendLine("Customer's applications:");
        if (applications.Count == 0) sb.AppendLine("- none");
        foreach (var a in applications)
        {
            sb.AppendLine($"- {a.Product}: {Words(a.Status)} (opened {a.CreatedAt:yyyy-MM-dd}){(a.IsTicketSubject ? linkedMarker : "")}");
            if (a.OfficerReason is { } reason) sb.AppendLine($"  Officer's reason: {reason}");
            if (a.SalarySlip is { } slip) sb.AppendLine($"  Salary slip: {slip}");
        }
        sb.AppendLine();
        sb.AppendLine("Customer's KYC documents:");
        foreach (var type in KycTypes)
        {
            var doc = kyc.FirstOrDefault(k => k.Type == type);
            var line = doc is null ? "not uploaded" : Words(doc.Status);
            if (doc?.RejectReason is { } why) line += $" (reason: {Clip(why)})";
            sb.AppendLine($"- {Words(type)}: {line}");
        }
    }

    /// <summary>"ActionRequired" → "Action Required", "KycPending" → "KYC Pending".</summary>
    public static string Words(string value) => Regex.Replace(value, "([a-z])([A-Z])", "$1 $2").Replace("Kyc", "KYC");

    private static string? Rejected(KycDocumentStatus? status, string? reason) =>
        status == KycDocumentStatus.Rejected && !string.IsNullOrWhiteSpace(reason) ? reason : null;

    private static string Clip(string text)
    {
        var flat = text.ReplaceLineEndings(" ").Trim();
        return flat.Length > MaxReasonChars ? flat[..MaxReasonChars] + "…" : flat;
    }
}

/// <param name="IsTicketSubject">True for the application the conversation is about.</param>
/// <param name="OfficerReason">Reason for a Rejected or ActionRequired decision, if any.</param>
/// <param name="SalarySlip">Loans only: readable salary slip status, with the officer's reason when rejected.</param>
/// <param name="Id">Server-side only; never written into model text.</param>
/// <param name="Code">Product code (SAVINGS or LOAN).</param>
public record ApplicationFact(string Product, string Status, DateTime CreatedAt, bool IsTicketSubject = false,
    string? OfficerReason = null, string? SalarySlip = null, Guid Id = default, string? Code = null);
public record KycFact(string Type, string Status, string? RejectReason = null);
