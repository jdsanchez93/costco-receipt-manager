namespace CostcoReceipts.Api.Data.Entities;

/// <summary>
/// Someone with an account who signed in through a share link and said
/// "that's me" about a placeholder on the receipt. The claim repointed that
/// one membership at the uploader's contact for them, and this row records
/// it: who, as whom, through which link, and what the uploader made of it.
///
/// It outlives what it points at, because it is also the record of what a
/// leaked link was used for: removing the member or merging the placeholder
/// away leaves the claim with nulls there. Only deleting the receipt
/// removes it.
/// </summary>
public class ReceiptMemberClaim
{
    public long Id { get; set; }
    public string ReceiptId { get; set; } = string.Empty;
    /// <summary>The membership claimed. Null once that member is removed from the receipt.</summary>
    public long? ReceiptMemberId { get; set; }
    /// <summary>The link it was claimed through.</summary>
    public long? ReceiptShareId { get; set; }
    public string ClaimedByUserId { get; set; } = string.Empty;
    /// <summary>
    /// The placeholder the membership was claimed from, in the uploader's
    /// book. Null once it is merged into someone or deleted — including at
    /// claim time, when the claim leaves it on no receipts.
    /// </summary>
    public long? PlaceholderContactId { get; set; }
    /// <summary>The placeholder's name when it was claimed: "Jane Doe · joined as John".</summary>
    public string PlaceholderName { get; set; } = string.Empty;
    public DateTime ClaimedAt { get; set; }
    /// <summary>The uploader undid it, putting the membership back on a placeholder.</summary>
    public DateTime? UnlinkedAt { get; set; }
    /// <summary>
    /// The uploader said the claimer isn't the person behind the
    /// placeholder's other receipts, so the contacts page stops asking.
    /// </summary>
    public DateTime? DismissedAt { get; set; }

    public Receipt Receipt { get; set; } = null!;
    public ReceiptMember? ReceiptMember { get; set; }
    public ReceiptShare? ReceiptShare { get; set; }
    public User ClaimedBy { get; set; } = null!;
    public Contact? PlaceholderContact { get; set; }
}
