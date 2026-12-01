using CostcoReceipts.Api.Authorization;
using CostcoReceipts.Api.Data;
using CostcoReceipts.Api.Data.Entities;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;

namespace CostcoReceipts.Api.Services;

public enum ClaimOutcome
{
    Claimed,
    /// <summary>The link is unknown, deactivated or expired.</summary>
    LinkNotFound,
    MemberNotFound,
    /// <summary>The caller is on the receipt already, through this spot or another.</summary>
    AlreadyMember,
    /// <summary>The spot has an account behind it already.</summary>
    AlreadyJoined,
    /// <summary>Someone else's claim of the same spot won.</summary>
    Conflict,
}

public sealed record ClaimResult(ClaimOutcome Outcome, string ReceiptId = "", string Name = "");

public enum UnlinkOutcome
{
    Unlinked,
    NotFound,
    /// <summary>The member didn't join by claiming a spot, so there's no placeholder to go back to.</summary>
    NotClaimed,
    /// <summary>The caller would be unlinking themselves off the receipt.</summary>
    Self,
    /// <summary>The placeholder they claimed is on the receipt again, as another member.</summary>
    PlaceholderOnReceipt,
    /// <summary>The membership changed underneath the unlink.</summary>
    Conflict,
}

public sealed record UnlinkResult(UnlinkOutcome Outcome, string Name = "");

/// <summary>
/// Claiming a spot on a receipt through its share link, and the uploader
/// undoing that.
///
/// A claim covers one receipt: it repoints that one membership at the
/// uploader's contact for the claimer, leaving the placeholder on the
/// uploader's other receipts for them to review, and introduces the two
/// both ways so the uploader can pick them directly from then on. It never
/// makes anyone an owner. See docs/redesign-plan.md, "Contacts and
/// claiming".
/// </summary>
public class MemberClaims
{
    private readonly AppDbContext _db;

    public MemberClaims(AppDbContext db)
    {
        _db = db;
    }

    public async Task<ClaimResult> ClaimAsync(
        string shareToken, long memberId, string callerUserId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var share = await _db.ReceiptShares
            .AsNoTracking()
            .Where(s => s.ShareToken == shareToken)
            .Select(s => new { s.Id, s.ReceiptId, s.IsActive, s.ExpiresAt, UploaderId = s.Receipt.OwnerUserId })
            .FirstOrDefaultAsync(ct);
        if (share is null || !share.IsActive || share.ExpiresAt < now)
            return new(ClaimOutcome.LinkNotFound);

        var receiptId = share.ReceiptId;
        if (await _db.ReceiptMembers.AnyAsync(m => m.ReceiptId == receiptId && m.Contact.UserId == callerUserId, ct))
            return new(ClaimOutcome.AlreadyMember, receiptId);

        var member = await _db.ReceiptMembers
            .AsNoTracking()
            .Where(m => m.Id == memberId && m.ReceiptId == receiptId)
            .Select(m => new { m.ContactId, m.Contact.UserId, m.Contact.DisplayName })
            .FirstOrDefaultAsync(ct);
        if (member is null) return new(ClaimOutcome.MemberNotFound, receiptId);
        if (member.UserId is not null) return new(ClaimOutcome.AlreadyJoined, receiptId);

        // Read ahead of the transaction, which then makes no plain reads
        // before the move: see the catch for CheckRead.
        var uploaderName = await _db.Users
            .Where(u => u.UserId == share.UploaderId)
            .Select(u => u.DisplayName)
            .FirstAsync(ct);

        try
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);

            // The uploader's label for the claimer starts as the name they
            // gave the spot. Receipts show the claimer's own name anyway
            // (MemberNames); this is what shows while they have none.
            var claimerContactId = await UpsertContactAsync(share.UploaderId, callerUserId, member.DisplayName, now, ct);
            if (share.UploaderId != callerUserId)
                await UpsertContactAsync(callerUserId, share.UploaderId, uploaderName, now, ct);

            // Conditional on the placeholder, so of two claims of one spot
            // only the first to commit moves it: the second waits on the row
            // lock, then finds it no longer the placeholder's.
            var moved = await _db.ReceiptMembers
                .Where(m => m.Id == memberId && m.ContactId == member.ContactId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.ContactId, claimerContactId)
                    // A forwarded link shouldn't hand over control of the
                    // receipt. The uploader can promote them afterwards.
                    .SetProperty(m => m.Role, m => m.Role == ReceiptRoles.Owner ? ReceiptRoles.Editor : m.Role)
                    .SetProperty(m => m.UpdatedAt, now), ct);
            if (moved == 0) return new(ClaimOutcome.Conflict, receiptId, member.DisplayName);

            _db.ReceiptMemberClaims.Add(new ReceiptMemberClaim
            {
                ReceiptId = receiptId,
                ReceiptMemberId = memberId,
                ReceiptShareId = share.Id,
                ClaimedByUserId = callerUserId,
                PlaceholderContactId = member.ContactId,
                PlaceholderName = member.DisplayName,
                ClaimedAt = now,
            });
            await _db.SaveChangesAsync(ct);

            // A placeholder this leaves on no receipts has nothing left to
            // review, so it goes; the claim keeps its name.
            await DeleteIfUnusedAsync(c => c.ContactId == member.ContactId && c.UserId == null, ct);

            await tx.CommitAsync(ct);
            return new(ClaimOutcome.Claimed, receiptId);
        }
        catch (Exception ex) when (ErrorOf(ex) is MySqlErrorCode.DuplicateKeyEntry)
        {
            // The unique (ReceiptId, ContactId) index: the caller got onto
            // the receipt between the check above and the move, most likely
            // by claiming another spot at the same moment.
            return new(ClaimOutcome.AlreadyMember, receiptId);
        }
        catch (Exception ex) when (IsLostRace(ex))
        {
            return new(ClaimOutcome.Conflict, receiptId, member.DisplayName);
        }
    }

    /// <summary>
    /// Puts a claimed membership back on a placeholder — the one it was
    /// claimed from, or a new one with that name if it's gone — keeping its
    /// role and items. The introduction the claim made is undone too, if
    /// nothing has come of it yet.
    /// </summary>
    public async Task<UnlinkResult> UnlinkAsync(
        string receiptId, long memberId, string callerUserId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var member = await _db.ReceiptMembers
            .AsNoTracking()
            .Where(m => m.Id == memberId && m.ReceiptId == receiptId)
            .Select(m => new { m.ContactId, m.Contact.UserId, UploaderId = m.Receipt.OwnerUserId })
            .FirstOrDefaultAsync(ct);
        if (member is null) return new(UnlinkOutcome.NotFound);

        var claim = member.UserId is null
            ? null
            : await _db.ReceiptMemberClaims
                .Where(c => c.ReceiptMemberId == memberId && c.ClaimedByUserId == member.UserId && c.UnlinkedAt == null)
                .OrderByDescending(c => c.ClaimedAt)
                .FirstOrDefaultAsync(ct);
        if (claim is null) return new(UnlinkOutcome.NotClaimed);
        if (member.UserId == callerUserId) return new(UnlinkOutcome.Self);

        var claimerId = member.UserId!;
        var name = claim.PlaceholderName;
        try
        {
            await using var tx = await _db.Database.BeginTransactionAsync(ct);

            var placeholderId = claim.PlaceholderContactId is { } id
                && await _db.Contacts.AnyAsync(c => c.ContactId == id && c.OwnerUserId == member.UploaderId && c.UserId == null, ct)
                    ? id
                    : (long?)null;
            if (placeholderId is { } existing)
            {
                if (await _db.ReceiptMembers.AnyAsync(m => m.ReceiptId == receiptId && m.ContactId == existing, ct))
                    return new(UnlinkOutcome.PlaceholderOnReceipt, name);
            }
            else
            {
                var placeholder = new Contact { OwnerUserId = member.UploaderId, DisplayName = name, CreatedAt = now };
                _db.Contacts.Add(placeholder);
                await _db.SaveChangesAsync(ct);
                placeholderId = placeholder.ContactId;
            }

            var moved = await _db.ReceiptMembers
                .Where(m => m.Id == memberId && m.ContactId == member.ContactId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(m => m.ContactId, placeholderId.Value)
                    .SetProperty(m => m.UpdatedAt, now), ct);
            if (moved == 0) return new(UnlinkOutcome.Conflict, name);

            claim.UnlinkedAt = now;
            await _db.SaveChangesAsync(ct);

            if (claimerId != member.UploaderId)
                await ForgetIntroductionAsync(member.UploaderId, claimerId, ct);

            await tx.CommitAsync(ct);
            return new(UnlinkOutcome.Unlinked, name);
        }
        catch (Exception ex) when (ErrorOf(ex) is MySqlErrorCode.DuplicateKeyEntry)
        {
            // The placeholder was added back to the receipt mid-way.
            return new(UnlinkOutcome.PlaceholderOnReceipt, name);
        }
        catch (Exception ex) when (IsLostRace(ex))
        {
            return new(UnlinkOutcome.Conflict, name);
        }
    }

    /// <summary>
    /// The current claim behind each of <paramref name="members"/> that has
    /// one, as the name of the placeholder it was claimed from. A claim only
    /// counts while its claimer still holds the spot.
    /// </summary>
    public async Task<Dictionary<long, string>> ClaimedAsAsync(
        string receiptId, IEnumerable<(long MemberId, string? UserId)> members, CancellationToken ct)
    {
        var holders = members
            .Where(m => m.UserId is not null)
            .ToDictionary(m => m.MemberId, m => m.UserId!);
        if (holders.Count == 0) return [];

        var ids = holders.Keys.ToList();
        var claims = await _db.ReceiptMemberClaims
            .AsNoTracking()
            .Where(c => c.ReceiptId == receiptId && c.UnlinkedAt == null
                && c.ReceiptMemberId != null && ids.Contains(c.ReceiptMemberId.Value))
            .OrderByDescending(c => c.ClaimedAt)
            .Select(c => new { MemberId = c.ReceiptMemberId!.Value, c.ClaimedByUserId, c.PlaceholderName })
            .ToListAsync(ct);

        var result = new Dictionary<long, string>();
        foreach (var c in claims)
        {
            if (holders[c.MemberId] == c.ClaimedByUserId) result.TryAdd(c.MemberId, c.PlaceholderName);
        }
        return result;
    }

    /// <summary>
    /// The contact in <paramref name="ownerUserId"/>'s book for
    /// <paramref name="userId"/>, created with <paramref name="name"/> if
    /// there is none. Race-safe on the (OwnerUserId, UserId) unique index,
    /// as UserProvisioningMiddleware's upserts are; LAST_INSERT_ID(ContactId)
    /// hands back the id of whichever row is there, which a plain read after
    /// the upsert could miss inside the transaction's snapshot.
    /// </summary>
    private async Task<long> UpsertContactAsync(
        string ownerUserId, string userId, string name, DateTime now, CancellationToken ct)
    {
        await _db.Database.ExecuteSqlInterpolatedAsync($@"
            INSERT INTO contacts (OwnerUserId, UserId, DisplayName, CreatedAt)
            VALUES ({ownerUserId}, {userId}, {name}, {now})
            ON DUPLICATE KEY UPDATE ContactId = LAST_INSERT_ID(ContactId)", ct);
        return await _db.Database.SqlQuery<long>($"SELECT LAST_INSERT_ID() AS `Value`").SingleAsync(ct);
    }

    /// <summary>
    /// Removes the two people from each other's contacts while neither
    /// contact is on a receipt. It was mutual, so it goes both ways or not at
    /// all: one statement, which the memberships' Restrict FK refuses whole
    /// if either was added to a receipt since the check.
    /// </summary>
    private async Task ForgetIntroductionAsync(string uploaderId, string claimerId, CancellationToken ct)
    {
        var pair = _db.Contacts.Where(c =>
            (c.OwnerUserId == uploaderId && c.UserId == claimerId)
            || (c.OwnerUserId == claimerId && c.UserId == uploaderId));
        if (await pair.AnyAsync(c => c.Memberships.Any(), ct)) return;
        try
        {
            await pair.ExecuteDeleteAsync(ct);
        }
        catch (MySqlException ex) when (ex.ErrorCode is MySqlErrorCode.RowIsReferenced2)
        {
        }
    }

    /// <summary>
    /// Deletes the matching contacts that are on no receipts. One added to a
    /// receipt meanwhile is kept: the memberships' Restrict FK refuses the
    /// delete, which leaves the transaction itself intact.
    /// </summary>
    private async Task DeleteIfUnusedAsync(
        System.Linq.Expressions.Expression<Func<Contact, bool>> which, CancellationToken ct)
    {
        try
        {
            await _db.Contacts
                .Where(which)
                .Where(c => !c.Memberships.Any())
                .ExecuteDeleteAsync(ct);
        }
        catch (MySqlException ex) when (ex.ErrorCode is MySqlErrorCode.RowIsReferenced2)
        {
        }
    }

    /// <summary>
    /// The server's error code, whether it surfaced directly (ExecuteUpdate,
    /// raw SQL) or wrapped in a DbUpdateException (SaveChanges).
    /// </summary>
    private static MySqlErrorCode? ErrorOf(Exception ex) =>
        (ex as MySqlException ?? ex.InnerException as MySqlException)?.ErrorCode;

    /// <summary>
    /// Another transaction changed what this one was about to: a deadlock,
    /// or MariaDB's snapshot isolation (on by default since 11.6) refusing a
    /// write to a row changed since this transaction's first plain read
    /// (error 1020, "Record has changed since last read"). Either way the
    /// other one won, and a retry would re-check from scratch.
    /// </summary>
    private static bool IsLostRace(Exception ex) =>
        ErrorOf(ex) is MySqlErrorCode.LockDeadlock or MySqlErrorCode.CheckRead;
}
