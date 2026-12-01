using CostcoReceipts.Api.Authorization;
using CostcoReceipts.Api.Data;
using CostcoReceipts.Api.Models;
using CostcoReceipts.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;

namespace CostcoReceipts.Api.Controllers;

/// <summary>
/// The caller's address book: the people they have put on receipts they
/// uploaded, and anyone who joined one of those through a share link. Only ever the caller's own book — a contact id from someone
/// else's is never readable or writable here, and reads as not found. The
/// caller's self-contact is hidden throughout.
/// </summary>
[ApiController]
[Route("api/contacts")]
[Authorize]
public class ContactsController : ControllerBase
{
    private const int MaxNameLength = 256;

    private readonly AppDbContext _db;
    private readonly ContactMerger _merger;

    public ContactsController(AppDbContext db, ContactMerger merger)
    {
        _db = db;
        _merger = merger;
    }

    /// <summary>
    /// The caller's contacts, most recently used first. <paramref name="q"/>
    /// keeps the names containing it and puts exact matches on top.
    /// <paramref name="forReceipt"/> marks the contacts on the receipt the
    /// caller uploaded just before that one, for "Same people as last
    /// receipt".
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> GetContacts(
        [FromQuery] string? q,
        [FromQuery] string? forReceipt,
        CancellationToken ct)
    {
        var userId = User.GetUserId()!;
        var book = await LoadBookAsync(userId, ct);

        var onPrevious = await ContactsOnPreviousReceiptAsync(userId, forReceipt, ct);
        foreach (var c in book) c.OnPreviousReceipt = onPrevious.Contains(c.ContactId);

        var query = q?.Trim() ?? string.Empty;
        var contacts = book
            .Where(c => query.Length == 0 || c.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase))
            // Stable, so the book's recency order holds within each half.
            .OrderByDescending(c => query.Length > 0 && string.Equals(c.DisplayName, query, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return Ok(contacts);
    }

    /// <summary>
    /// What the contacts page asks the caller to look at: claims on their
    /// receipts, whose placeholders may be the claimer elsewhere too, and
    /// placeholders that share a name. Its length is the side nav's badge.
    /// </summary>
    [HttpGet("review")]
    public async Task<IActionResult> GetReview(CancellationToken ct)
    {
        var userId = User.GetUserId()!;
        var book = await LoadBookAsync(userId, ct);
        var review = new ContactReviewDto();

        var placeholders = book.Where(c => !c.HasAccount).ToList();
        review.Claims = await ClaimPromptsAsync(userId, book, placeholders, ct);

        // A placeholder a claim asks about is that question's to settle, not
        // also a duplicate's.
        var asked = review.Claims
            .SelectMany(c => c.SameName.Prepend(c.Placeholder))
            .OfType<ContactDto>()
            .Select(c => c.ContactId)
            .ToHashSet();
        var groups = placeholders
            .Where(c => !asked.Contains(c.ContactId))
            .GroupBy(c => ContactMerger.NameKey(c.DisplayName))
            .Where(g => g.Count() > 1)
            .Select(g => g.ToList())
            .ToList();
        if (groups.Count == 0) return Ok(review);

        var receiptsOf = await ReceiptsOfAsync(groups.SelectMany(g => g).Select(c => c.ContactId), ct);

        // The book is in recency order, and grouping keeps it, so each
        // group's first contact is its most recently used.
        review.Duplicates = groups
            .Select(g => new DuplicateContactsDto
            {
                DisplayName = g[0].DisplayName.Trim(),
                Contacts = g,
                // A contact is on a receipt at most once (unique index),
                // so a receipt id that repeats has two of them on it.
                CanMergeAll = g
                    .SelectMany(c => receiptsOf[c.ContactId])
                    .GroupBy(r => r)
                    .All(r => r.Count() == 1),
            })
            .ToList();
        return Ok(review);
    }

    /// <summary>
    /// "None of these are them": stops asking about a claim. It covers every
    /// claim the prompt stood for — the claimer's, of placeholders with that
    /// name — so an older one doesn't take its place.
    /// </summary>
    [HttpPost("claims/{claimId:long}/dismiss")]
    public async Task<IActionResult> DismissClaim(long claimId, CancellationToken ct)
    {
        var userId = User.GetUserId()!;
        var claim = await _db.ReceiptMemberClaims
            .AsNoTracking()
            .Where(c => c.Id == claimId && c.Receipt.OwnerUserId == userId)
            .Select(c => new { c.ClaimedByUserId, c.PlaceholderName })
            .FirstOrDefaultAsync(ct);
        if (claim is null) return NotFound(new { error = "Claim not found" });

        var key = ContactMerger.NameKey(claim.PlaceholderName);
        var open = await _db.ReceiptMemberClaims
            .Where(c => c.Receipt.OwnerUserId == userId && c.ClaimedByUserId == claim.ClaimedByUserId && c.DismissedAt == null)
            .ToListAsync(ct);
        var now = DateTime.UtcNow;
        foreach (var c in open.Where(c => ContactMerger.NameKey(c.PlaceholderName) == key)) c.DismissedAt = now;
        await _db.SaveChangesAsync(ct);

        return NoContent();
    }

    /// <summary>A contact's page: the receipts they're on, and who they could be merged into.</summary>
    [HttpGet("{contactId:long}")]
    public async Task<IActionResult> GetContact(long contactId, CancellationToken ct)
    {
        var userId = User.GetUserId()!;
        var book = await LoadBookAsync(userId, ct);
        var contact = book.FirstOrDefault(c => c.ContactId == contactId);
        if (contact is null) return NotFound(new { error = "Contact not found" });

        var receipts = await _db.ReceiptMembers
            .AsNoTracking()
            .Where(m => m.ContactId == contactId)
            .OrderByDescending(m => m.Receipt.CreatedAt)
            .Select(m => new ContactReceiptDto
            {
                ReceiptId = m.ReceiptId,
                CreatedAt = m.Receipt.CreatedAt,
                ItemCount = m.Receipt.Items.Count(),
                MemberCount = m.Receipt.Members.Count(),
            })
            .ToListAsync(ct);

        var detail = new ContactDetailDto { Contact = contact, Receipts = receipts };
        if (!contact.HasAccount)
        {
            var receiptIds = receipts.Select(r => r.ReceiptId).ToList();
            var onTheirReceipts = (await _db.ReceiptMembers
                    .AsNoTracking()
                    .Where(m => receiptIds.Contains(m.ReceiptId))
                    .Select(m => m.ContactId)
                    .Distinct()
                    .ToListAsync(ct))
                .ToHashSet();

            var key = ContactMerger.NameKey(contact.DisplayName);
            detail.MergeTargets = book
                .Where(c => c.ContactId != contactId && !onTheirReceipts.Contains(c.ContactId))
                .OrderByDescending(c => ContactMerger.NameKey(c.DisplayName) == key)
                .ToList();
        }

        return Ok(detail);
    }

    /// <summary>Rename a placeholder. An account's name belongs to its user (<c>/api/me</c>).</summary>
    [HttpPatch("{contactId:long}")]
    public async Task<IActionResult> UpdateContact(
        long contactId, [FromBody] UpdateContactRequest request, CancellationToken ct)
    {
        var userId = User.GetUserId()!;
        var name = request.DisplayName?.Trim();
        if (string.IsNullOrEmpty(name)) return BadRequest(new { error = "A name is required" });
        if (name.Length > MaxNameLength)
            return BadRequest(new { error = $"A name can be at most {MaxNameLength} characters" });

        var contact = await _db.Contacts
            .Include(c => c.User)
            .FirstOrDefaultAsync(c => c.ContactId == contactId && c.OwnerUserId == userId && c.UserId != userId, ct);
        if (contact is null) return NotFound(new { error = "Contact not found" });
        if (contact.UserId is not null)
            return Conflict(new { error = $"Only {MemberNames.Of(contact)} can change their name." });

        contact.DisplayName = name;
        await _db.SaveChangesAsync(ct);

        var book = await LoadBookAsync(userId, ct);
        return Ok(book.First(c => c.ContactId == contactId));
    }

    /// <summary>
    /// Remove a placeholder that is on no receipts. One that is on some is
    /// merged instead, which keeps its items; the memberships' Restrict FK
    /// would refuse the delete anyway. Accounts stay: there is no way to add
    /// one back but another claim.
    /// </summary>
    [HttpDelete("{contactId:long}")]
    public async Task<IActionResult> DeleteContact(long contactId, CancellationToken ct)
    {
        var userId = User.GetUserId()!;
        var contact = await _db.Contacts
            .AsNoTracking()
            .Include(c => c.User)
            .Where(c => c.ContactId == contactId && c.OwnerUserId == userId && c.UserId != userId)
            .Select(c => new { Contact = c, Receipts = c.Memberships.Count() })
            .FirstOrDefaultAsync(ct);
        if (contact is null) return NotFound(new { error = "Contact not found" });

        var name = MemberNames.Of(contact.Contact);
        if (contact.Contact.UserId is not null)
            return Conflict(new { error = $"{name} has an account, so they stay in your contacts." });
        if (contact.Receipts > 0)
            return Conflict(new { error = $"{name} is on {ReceiptCount(contact.Receipts)}. Merge them into someone instead." });

        try
        {
            await _db.Contacts.Where(c => c.ContactId == contactId).ExecuteDeleteAsync(ct);
        }
        catch (MySqlException ex) when (ex.ErrorCode is MySqlErrorCode.RowIsReferenced2)
        {
            return Conflict(new { error = $"{name} was just added to a receipt. Merge them into someone instead." });
        }

        return NoContent();
    }

    /// <summary>
    /// Fold this placeholder into <see cref="MergeContactRequest.IntoContactId"/>,
    /// which takes over its receipts, roles and items. See <see cref="ContactMerger"/>.
    /// Returns the contact merged into.
    /// </summary>
    [HttpPost("{contactId:long}/merge")]
    public async Task<IActionResult> MergeContact(
        long contactId, [FromBody] MergeContactRequest request, CancellationToken ct)
    {
        var userId = User.GetUserId()!;
        var result = await _merger.MergeAsync(userId, contactId, request.IntoContactId, ct);

        switch (result.Outcome)
        {
            case ContactMergeOutcome.Merged:
                var book = await LoadBookAsync(userId, ct);
                return Ok(book.First(c => c.ContactId == request.IntoContactId));
            case ContactMergeOutcome.SameContact:
                return BadRequest(new { error = "A contact can't be merged into itself." });
            case ContactMergeOutcome.SourceHasAccount:
                return Conflict(new { error = "Only someone without an account can be merged into another contact." });
            case ContactMergeOutcome.SharedReceipt:
                return Conflict(new { error = $"They're both on {ReceiptCount(result.SharedReceipts)}, so they're different people." });
            case ContactMergeOutcome.Conflict:
                return Conflict(new { error = "Their receipts changed while merging. Try again." });
            default:
                return NotFound(new { error = "Contact not found" });
        }
    }

    /// <summary>
    /// The caller's whole book bar their self-contact, most recently used
    /// first. A book is one person's contacts, so it is small enough to rank
    /// and filter in memory — which the shown name needs anyway (MemberNames).
    /// </summary>
    private async Task<List<ContactDto>> LoadBookAsync(string userId, CancellationToken ct)
    {
        var rows = await _db.Contacts
            .AsNoTracking()
            .Include(c => c.User)
            .Where(c => c.OwnerUserId == userId && c.UserId != userId)
            .Select(c => new
            {
                Contact = c,
                ReceiptCount = c.Memberships.Count(),
                LastUsedAt = c.Memberships.Max(m => (DateTime?)m.AddedAt),
            })
            .ToListAsync(ct);

        return rows
            .Select(r => new ContactDto
            {
                ContactId = r.Contact.ContactId,
                DisplayName = MemberNames.Of(r.Contact),
                HasAccount = r.Contact.UserId is not null,
                ReceiptCount = r.ReceiptCount,
                LastUsedAt = r.LastUsedAt,
            })
            .OrderByDescending(c => c.LastUsedAt)
            .ThenByDescending(c => c.ReceiptCount)
            .ThenBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string ReceiptCount(int n) => n == 1 ? "1 receipt" : $"{n} receipts";

    /// <summary>
    /// One prompt per claimer and claimed name, from the newest such claim
    /// the caller hasn't dismissed or unlinked. It suggests the placeholder
    /// they claimed and any others with its name, leaving out any on no
    /// receipts (nothing to move) or on a receipt with the claimer (a
    /// different person, and the merge would refuse). A prompt with nothing
    /// left to suggest is settled, and not shown.
    /// </summary>
    private async Task<List<ClaimReviewDto>> ClaimPromptsAsync(
        string userId, List<ContactDto> book, List<ContactDto> placeholders, CancellationToken ct)
    {
        var claims = await _db.ReceiptMemberClaims
            .AsNoTracking()
            .Where(c => c.Receipt.OwnerUserId == userId && c.ClaimedByUserId != userId
                && c.UnlinkedAt == null && c.DismissedAt == null)
            .OrderByDescending(c => c.ClaimedAt)
            .Select(c => new { c.Id, c.ReceiptId, c.ClaimedByUserId, c.PlaceholderContactId, c.PlaceholderName, c.ClaimedAt })
            .ToListAsync(ct);
        if (claims.Count == 0) return [];

        var claimerIds = claims.Select(c => c.ClaimedByUserId).Distinct().ToList();
        var claimerContactOf = await _db.Contacts
            .AsNoTracking()
            .Where(c => c.OwnerUserId == userId && c.UserId != null && claimerIds.Contains(c.UserId))
            .ToDictionaryAsync(c => c.UserId!, c => c.ContactId, ct);
        var byId = book.ToDictionary(c => c.ContactId);
        var candidates = placeholders.Where(p => p.ReceiptCount > 0).ToList();
        var receiptsOf = await ReceiptsOfAsync(
            candidates.Select(c => c.ContactId).Concat(claimerContactOf.Values), ct);

        var prompts = new List<ClaimReviewDto>();
        // Newest first, and grouping keeps it.
        foreach (var group in claims.GroupBy(c => (c.ClaimedByUserId, Key: ContactMerger.NameKey(c.PlaceholderName))))
        {
            if (!claimerContactOf.TryGetValue(group.Key.ClaimedByUserId, out var claimerContactId)
                || !byId.TryGetValue(claimerContactId, out var claimer))
                continue;

            var theirs = receiptsOf[claimerContactId].ToHashSet();
            var claimedIds = group.Select(c => c.PlaceholderContactId).OfType<long>().ToHashSet();
            var suggested = candidates
                .Where(p => claimedIds.Contains(p.ContactId) || ContactMerger.NameKey(p.DisplayName) == group.Key.Key)
                .Where(p => !receiptsOf[p.ContactId].Any(theirs.Contains))
                .ToList();
            if (suggested.Count == 0) continue;

            var newest = group.First();
            var placeholder = suggested.FirstOrDefault(p => p.ContactId == newest.PlaceholderContactId)
                ?? suggested.FirstOrDefault(p => claimedIds.Contains(p.ContactId));
            prompts.Add(new ClaimReviewDto
            {
                ClaimId = newest.Id,
                ReceiptId = newest.ReceiptId,
                ClaimedAt = newest.ClaimedAt,
                ClaimedAs = newest.PlaceholderName,
                Claimer = claimer,
                Placeholder = placeholder,
                SameName = suggested.Where(p => p != placeholder).ToList(),
            });
        }
        return prompts;
    }

    /// <summary>The receipts each of <paramref name="contactIds"/> is on.</summary>
    private async Task<ILookup<long, string>> ReceiptsOfAsync(IEnumerable<long> contactIds, CancellationToken ct)
    {
        var ids = contactIds.Distinct().ToList();
        if (ids.Count == 0) return Array.Empty<long>().ToLookup(id => id, _ => string.Empty);
        return (await _db.ReceiptMembers
                .AsNoTracking()
                .Where(m => ids.Contains(m.ContactId))
                .Select(m => new { m.ContactId, m.ReceiptId })
                .ToListAsync(ct))
            .ToLookup(m => m.ContactId, m => m.ReceiptId);
    }

    /// <summary>
    /// Ids of the contacts on the receipt the caller uploaded most recently
    /// before <paramref name="receiptId"/>, skipping receipts nobody else
    /// was added to — an abandoned upload in between shouldn't empty the
    /// suggestion. Empty unless the caller uploaded <paramref name="receiptId"/>
    /// too: memberships only reference the uploader's book.
    /// </summary>
    private async Task<HashSet<long>> ContactsOnPreviousReceiptAsync(
        string userId, string? receiptId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(receiptId)) return [];

        var createdAt = await _db.Receipts
            .Where(r => r.ReceiptId == receiptId && r.OwnerUserId == userId)
            .Select(r => (DateTime?)r.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (createdAt is null) return [];

        var previousId = await _db.Receipts
            .Where(r => r.OwnerUserId == userId && r.ReceiptId != receiptId && r.CreatedAt <= createdAt
                && r.Members.Any(m => m.Contact.UserId != userId))
            .OrderByDescending(r => r.CreatedAt)
            .Select(r => r.ReceiptId)
            .FirstOrDefaultAsync(ct);
        if (previousId is null) return [];

        var ids = await _db.ReceiptMembers
            .Where(m => m.ReceiptId == previousId)
            .Select(m => m.ContactId)
            .ToListAsync(ct);
        return ids.ToHashSet();
    }
}
