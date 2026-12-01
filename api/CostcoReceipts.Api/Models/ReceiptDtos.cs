using System.Text.Json;
using CostcoReceipts.Api.Data.Entities;

namespace CostcoReceipts.Api.Models;

// Response DTOs shaped for the frontend.
// Identity fields (UserId, DisplayName, Email) come through the linked Contact,
// which lives in the receipt owner's address book — except the name of a
// member with an account, which is theirs (see MemberNames).

/// <summary>
/// The name a receipt member is shown under. A member with an account shows
/// the name they chose through <c>/api/me</c>, whatever the receipt owner
/// called their contact: the contact's name is the owner's label, and only a
/// placeholder shows it. The exception is an account still standing in its
/// sub for a name (see <see cref="MeDto.NeedsName"/>), where the owner's
/// label is the better of the two.
/// </summary>
public static class MemberNames
{
    /// <summary>Requires <see cref="Contact.User"/> to be loaded.</summary>
    public static string Of(Contact? contact)
    {
        if (contact is null) return string.Empty;
        var user = contact.User;
        return user is not null && user.DisplayName != user.UserId
            ? user.DisplayName
            : contact.DisplayName;
    }
}

public class ReceiptItemDto
{
    public long Id { get; set; }
    public string ReceiptId { get; set; } = string.Empty;
    public int ItemIndex { get; set; }
    public string? ItemNumber { get; set; }
    public string ItemName { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public decimal? Discount { get; set; }
    /// <summary>ReceiptMember ids (not user ids) assigned to this item.</summary>
    public List<long> AssignedMemberIds { get; set; } = new();
    public DateTime CreatedAt { get; set; }

    public static ReceiptItemDto From(ReceiptItem item) => new()
    {
        Id = item.Id,
        ReceiptId = item.ReceiptId,
        ItemIndex = item.ItemIndex,
        ItemNumber = item.ItemNumber,
        ItemName = item.ItemName,
        Price = item.Price,
        Discount = item.Discount,
        AssignedMemberIds = item.Assignments.Select(a => a.ReceiptMemberId).ToList(),
        CreatedAt = item.CreatedAt,
    };
}

public class ReceiptMemberDto
{
    public long Id { get; set; }
    public string ReceiptId { get; set; } = string.Empty;
    public long ContactId { get; set; }
    /// <summary>Auth0 sub if this member is an authenticated user; null for placeholders.</summary>
    public string? UserId { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string Role { get; set; } = string.Empty;
    public long? AddedByMemberId { get; set; }
    public DateTime AddedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    /// <summary>
    /// They joined by claiming a placeholder through a share link: its name,
    /// for "Jane Doe · joined as John". Null otherwise, and in the receipts
    /// list, which doesn't show it.
    /// </summary>
    public string? ClaimedAs { get; set; }

    /// <summary>
    /// Requires the ReceiptMember to be loaded with
    /// .Include(m => m.Contact).ThenInclude(c => c.User).
    /// </summary>
    public static ReceiptMemberDto From(ReceiptMember m, string? claimedAs = null) => new()
    {
        Id = m.Id,
        ReceiptId = m.ReceiptId,
        ContactId = m.ContactId,
        UserId = m.Contact?.UserId,
        DisplayName = MemberNames.Of(m.Contact),
        Email = m.Contact?.Email,
        Role = m.Role,
        AddedByMemberId = m.AddedByMemberId,
        AddedAt = m.AddedAt,
        UpdatedAt = m.UpdatedAt,
        ClaimedAs = claimedAs,
    };
}

/// <summary>
/// An entry in the caller's address book, as the people picker shows it.
/// No Auth0 sub and no email: the picker only needs to tell people apart.
/// </summary>
public class ContactDto
{
    public long ContactId { get; set; }
    /// <summary>The account's own name when there is one (see <see cref="MemberNames"/>).</summary>
    public string DisplayName { get; set; } = string.Empty;
    public bool HasAccount { get; set; }
    /// <summary>How many receipts this contact is on.</summary>
    public int ReceiptCount { get; set; }
    /// <summary>When they were last added to a receipt; null if they are on none.</summary>
    public DateTime? LastUsedAt { get; set; }
    /// <summary>
    /// On the receipt the caller uploaded just before the one named by
    /// <c>forReceipt</c>. Always false without that parameter.
    /// </summary>
    public bool OnPreviousReceipt { get; set; }
}

/// <summary>A contact's page: who they are, where they are, and who they could be merged into.</summary>
public class ContactDetailDto
{
    public ContactDto Contact { get; set; } = new();
    /// <summary>The receipts this contact is on, newest first.</summary>
    public List<ContactReceiptDto> Receipts { get; set; } = new();
    /// <summary>
    /// The contacts this one can be merged into: everyone else in the book
    /// who isn't on a receipt with them, same name first. Empty for a
    /// contact with an account, which can't be merged away.
    /// </summary>
    public List<ContactDto> MergeTargets { get; set; } = new();
}

public class ContactReceiptDto
{
    public string ReceiptId { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public int ItemCount { get; set; }
    public int MemberCount { get; set; }
}

/// <summary>What the contacts page asks the owner to look at.</summary>
public class ContactReviewDto
{
    /// <summary>Newest first.</summary>
    public List<ClaimReviewDto> Claims { get; set; } = new();
    /// <summary>Leaves out anyone a claim is already asking about.</summary>
    public List<DuplicateContactsDto> Duplicates { get; set; } = new();
}

/// <summary>
/// Someone claimed a placeholder on one of the caller's receipts, which
/// moved only that receipt to them. Is it the same person on the
/// placeholder's other receipts, or behind other placeholders with that
/// name? Each one confirmed is a merge into <see cref="Claimer"/>; dismissing
/// says none of them are.
/// </summary>
public class ClaimReviewDto
{
    /// <summary>What dismissing names. Several claims of one name by one person show as one, the newest.</summary>
    public long ClaimId { get; set; }
    /// <summary>The receipt they claimed it on.</summary>
    public string ReceiptId { get; set; } = string.Empty;
    public DateTime ClaimedAt { get; set; }
    /// <summary>The placeholder's name when it was claimed.</summary>
    public string ClaimedAs { get; set; } = string.Empty;
    public ContactDto Claimer { get; set; } = new();
    /// <summary>The placeholder they claimed, while it is still on other receipts.</summary>
    public ContactDto? Placeholder { get; set; }
    /// <summary>Other placeholders with that name. None of these, or the placeholder, share a receipt with the claimer.</summary>
    public List<ContactDto> SameName { get; set; } = new();
}

/// <summary>
/// Placeholders in one book with the same name (<c>ContactMerger.NameKey</c>),
/// which are often one person added more than once.
/// </summary>
public class DuplicateContactsDto
{
    public string DisplayName { get; set; } = string.Empty;
    /// <summary>Most recently used first: the first is what the rest merge into.</summary>
    public List<ContactDto> Contacts { get; set; } = new();
    /// <summary>
    /// No two of them are on the same receipt, so they can all become one.
    /// Otherwise at least two are different people, and the owner tells
    /// them apart by renaming.
    /// </summary>
    public bool CanMergeAll { get; set; }
}

/// <summary>
/// Receipt-level metadata — currently just enough for the frontend to know
/// whether OCR has finished, without tacking a receipt-lifecycle field onto
/// an unrelated sub-resource (members, items, geometry). Also the natural
/// home for future receipt-level fields (e.g. a nickname, see redesign-plan.md).
/// </summary>
public class ReceiptSummaryDto
{
    public string ReceiptId { get; set; } = string.Empty;
    /// <summary>One of <see cref="ReceiptProcessingStatus"/>.</summary>
    public string ProcessingStatus { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    /// <summary>
    /// The caller uploaded this receipt, so its members come from the
    /// caller's own contacts and they get the contact picker. A co-owner
    /// doesn't: see <c>ReceiptMembersController.AddMember</c>.
    /// </summary>
    public bool UploadedByMe { get; set; }

    public static ReceiptSummaryDto From(Receipt r, string? callerUserId) => new()
    {
        ReceiptId = r.ReceiptId,
        ProcessingStatus = r.ProcessingStatus,
        CreatedAt = r.CreatedAt,
        UploadedByMe = callerUserId is not null && r.OwnerUserId == callerUserId,
    };
}

// ---- Geometry (unchanged) ----

public class GeometryDto
{
    public GeometryFieldDto? Subtotal { get; set; }
    public GeometryFieldDto? Tax { get; set; }
    public GeometryFieldDto? Total { get; set; }
    public SubtotalMatchDto SubtotalMatch { get; set; } = new();

    public static GeometryDto From(IEnumerable<ReceiptGeometry> rows, decimal calculatedSubtotal)
    {
        var dto = new GeometryDto();
        foreach (var row in rows)
        {
            var entry = GeometryEntryDto.From(row);
            var field = row.FieldName.ToLowerInvariant() switch
            {
                "subtotal" => dto.Subtotal ??= new GeometryFieldDto(),
                "tax" => dto.Tax ??= new GeometryFieldDto(),
                "total" => dto.Total ??= new GeometryFieldDto(),
                _ => null,
            };

            if (field is null) continue;

            if (string.Equals(row.FieldType, "label", StringComparison.OrdinalIgnoreCase))
                field.Label = entry;
            else if (string.Equals(row.FieldType, "value", StringComparison.OrdinalIgnoreCase))
                field.Value = entry;
        }

        dto.SubtotalMatch = SubtotalMatchDto.Compute(dto.Subtotal?.Value?.Text, calculatedSubtotal);
        return dto;
    }
}

/// <summary>
/// Server-computed comparison of the OCR'd subtotal against the sum of the
/// receipt's items. <see cref="Matches"/>/<see cref="OcrSubtotal"/>/
/// <see cref="Difference"/> are all null when Textract has no subtotal field
/// or it's unparseable — the frontend renders that as "unverified", not a
/// false mismatch.
/// </summary>
public class SubtotalMatchDto
{
    public decimal? OcrSubtotal { get; set; }
    public decimal CalculatedSubtotal { get; set; }
    public decimal? Difference { get; set; }
    public bool? Matches { get; set; }

    public static SubtotalMatchDto Compute(string? ocrSubtotalText, decimal calculatedSubtotal)
    {
        var ocr = ReceiptCalculations.ParseCurrency(ocrSubtotalText);
        return new SubtotalMatchDto
        {
            OcrSubtotal = ocr,
            CalculatedSubtotal = calculatedSubtotal,
            Difference = ocr.HasValue ? Math.Abs(ocr.Value - calculatedSubtotal) : null,
            Matches = ocr.HasValue ? Math.Abs(ocr.Value - calculatedSubtotal) <= ReceiptCalculations.SubtotalTolerance : null,
        };
    }
}

public class GeometryFieldDto
{
    public GeometryEntryDto? Label { get; set; }
    public GeometryEntryDto? Value { get; set; }
}

public class GeometryEntryDto
{
    public string Text { get; set; } = string.Empty;
    public double Confidence { get; set; }
    public BoundingBoxDto BoundingBox { get; set; } = new();
    public List<PointDto> Polygon { get; set; } = new();

    public static GeometryEntryDto From(ReceiptGeometry row) => new()
    {
        Text = row.Text,
        Confidence = row.Confidence,
        BoundingBox = new BoundingBoxDto
        {
            Width = row.BoundingBoxWidth,
            Height = row.BoundingBoxHeight,
            Left = row.BoundingBoxLeft,
            Top = row.BoundingBoxTop,
        },
        Polygon = ParsePolygon(row.PolygonJson),
    };

    private static List<PointDto> ParsePolygon(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try
        {
            return JsonSerializer.Deserialize<List<PointDto>>(json, JsonOpts) ?? new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };
}

public class BoundingBoxDto
{
    public double Width { get; set; }
    public double Height { get; set; }
    public double Left { get; set; }
    public double Top { get; set; }
}

public class PointDto
{
    public double X { get; set; }
    public double Y { get; set; }
}

public class ShareInfoDto
{
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
}

/// <summary>
/// A member as anyone holding a share link sees them: enough to label items
/// and totals, and nothing else. No email and no Auth0 sub, since the
/// viewer may be anyone the link was forwarded to.
/// </summary>
public class SharedMemberDto
{
    public long Id { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    /// <summary>There's an account behind this spot, so it can't be claimed.</summary>
    public bool HasJoined { get; set; }

    /// <summary>Requires .Include(m => m.Contact).ThenInclude(c => c.User).</summary>
    public static SharedMemberDto From(ReceiptMember m) => new()
    {
        Id = m.Id,
        DisplayName = MemberNames.Of(m.Contact),
        HasJoined = m.Contact.UserId is not null,
    };
}

/// <summary>Values of <c>Kind</c> on the two shared-receipt responses.</summary>
public static class SharedReceiptKinds
{
    /// <summary>The receipt itself, as anyone with the link sees it.</summary>
    public const string Public = "public";

    /// <summary>The caller is a member, so the client opens the receipt in the app instead.</summary>
    public const string Member = "member";
}

public class SharedReceiptResponse
{
    public string Kind { get; set; } = SharedReceiptKinds.Public;
    public string ReceiptId { get; set; } = string.Empty;
    public List<ReceiptItemDto> Items { get; set; } = new();
    public List<SharedMemberDto> Members { get; set; } = new();
    /// <summary>
    /// The uploader's spot, for "Ask Jordan to add you": whoever claims a
    /// spot is introduced to them. Null if they've left the receipt.
    /// </summary>
    public long? OwnerMemberId { get; set; }
    public GeometryDto Geometry { get; set; } = new();
    public ShareInfoDto ShareInfo { get; set; } = new();
}

/// <summary>The receipt a claim joined, for the client to open.</summary>
public class ClaimMemberResponse
{
    public string ReceiptId { get; set; } = string.Empty;
}

/// <summary>
/// Returned instead of <see cref="SharedReceiptResponse"/> when the caller is
/// signed in and already a member of the link's receipt.
/// </summary>
public class SharedReceiptMemberResponse
{
    public string Kind { get; set; } = SharedReceiptKinds.Member;
    public string ReceiptId { get; set; } = string.Empty;
}

/// <summary>
/// The caller's own profile, read from their users row — the same name every
/// receipt they're on shows (see <see cref="MemberNames"/>).
/// </summary>
public class MeDto
{
    public string UserId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? Email { get; set; }
    /// <summary>
    /// The name is still the sub, standing in because the /userinfo fetch
    /// failed. The client prompts for a real one.
    /// </summary>
    public bool NeedsName { get; set; }

    public static MeDto From(User user) => new()
    {
        UserId = user.UserId,
        DisplayName = user.DisplayName,
        Email = user.Email,
        NeedsName = user.DisplayName == user.UserId,
    };
}
