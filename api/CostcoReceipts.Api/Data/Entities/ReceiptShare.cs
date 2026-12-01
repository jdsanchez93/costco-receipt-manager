namespace CostcoReceipts.Api.Data.Entities;

public class ReceiptShare
{
    public long Id { get; set; }
    public string ReceiptId { get; set; } = string.Empty;
    public string ShareToken { get; set; } = string.Empty;
    public string OwnerUserId { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public bool IsActive { get; set; } = true;
    /// <summary>
    /// Never incremented, and no longer sent: what a link was used for is
    /// its claims (<see cref="ReceiptMemberClaim"/>). Left in place because
    /// migrations stay additive.
    /// </summary>
    public int CurrentUses { get; set; }

    public Receipt Receipt { get; set; } = null!;
    public User Owner { get; set; } = null!;
}
