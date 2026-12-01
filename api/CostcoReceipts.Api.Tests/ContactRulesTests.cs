using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;

namespace CostcoReceipts.Api.Tests;

/// <summary>The book's boundaries and the merge's one-receipt rule, which a claim leans on.</summary>
[Collection(ApiCollection.Name)]
public class ContactRulesTests(ApiFactory api)
{
    private readonly Seed _seed = new(api);

    [Fact]
    public async Task A_contact_from_another_owners_book_reads_as_not_found()
    {
        var jordan = await _seed.UserAsync("Jordan");
        var priya = await _seed.UserAsync("Priya");
        var receiptId = await _seed.ReceiptAsync(jordan);
        var priyasSam = await _seed.PlaceholderAsync(priya, "Sam");
        var jordansSam = await _seed.PlaceholderAsync(jordan, "Sam");
        var client = api.As(jordan);

        var add = await client.PostAsJsonAsync($"/api/receipts/receipt/{receiptId}/members", new { contactId = priyasSam });
        var read = await client.GetAsync($"/api/contacts/{priyasSam}");
        var merge = await client.PostAsJsonAsync($"/api/contacts/{jordansSam}/merge", new { intoContactId = priyasSam });

        Assert.Equal(HttpStatusCode.NotFound, add.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, merge.StatusCode);
        Assert.Equal(0, await api.WithDbAsync(db => db.ReceiptMembers.CountAsync(m => m.ContactId == priyasSam)));
    }

    [Fact]
    public async Task Two_contacts_on_one_receipt_dont_merge()
    {
        var jordan = await _seed.UserAsync("Jordan");
        var receiptId = await _seed.ReceiptAsync(jordan);
        var john = await _seed.PlaceholderAsync(jordan, "John");
        var otherJohn = await _seed.PlaceholderAsync(jordan, "John");
        await _seed.MemberAsync(receiptId, john);
        await _seed.MemberAsync(receiptId, otherJohn);

        var merge = await api.As(jordan).PostAsJsonAsync($"/api/contacts/{john}/merge", new { intoContactId = otherJohn });

        Assert.Equal(HttpStatusCode.Conflict, merge.StatusCode);
        Assert.Equal(2, await api.WithDbAsync(db => db.ReceiptMembers.CountAsync(m => m.ReceiptId == receiptId && (m.ContactId == john || m.ContactId == otherJohn))));
    }
}
