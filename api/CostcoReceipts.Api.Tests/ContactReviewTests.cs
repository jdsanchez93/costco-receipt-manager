using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace CostcoReceipts.Api.Tests;

[Collection(ApiCollection.Name)]
public class ContactReviewTests(ApiFactory api)
{
    private readonly Seed _seed = new(api);

    private sealed record Setup(string Jordan, string Jane, long John, long OtherJohn, long JaneInJordans);

    /// <summary>
    /// Jordan has John on three receipts and another John on one. Jane
    /// claims John on the first.
    /// </summary>
    private async Task<Setup> ClaimedJohnAsync()
    {
        var jordan = await _seed.UserAsync("Jordan");
        var john = await _seed.PlaceholderAsync(jordan, "John");
        var otherJohn = await _seed.PlaceholderAsync(jordan, "john ");
        var receipts = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var r = await _seed.ReceiptAsync(jordan);
            await _seed.MemberAsync(r, john);
            receipts.Add(r);
        }
        await _seed.MemberAsync(await _seed.ReceiptAsync(jordan), otherJohn);

        var token = await _seed.LinkAsync(receipts[0], jordan);
        var spot = await api.WithDbAsync(db =>
            db.ReceiptMembers.Where(m => m.ReceiptId == receipts[0] && m.ContactId == john).Select(m => m.Id).SingleAsync());
        var jane = await _seed.UserAsync("Jane Doe");
        Assert.Equal(HttpStatusCode.OK, (await api.As(jane).ClaimAsync(token, spot)).StatusCode);

        var janeInJordans = await api.WithDbAsync(db =>
            db.Contacts.Where(c => c.OwnerUserId == jordan && c.UserId == jane).Select(c => c.ContactId).SingleAsync());
        return new(jordan, jane, john, otherJohn, janeInJordans);
    }

    private Task<JsonElement> ReviewAsync(string userId) =>
        api.As(userId).GetFromJsonAsync<JsonElement>("/api/contacts/review");

    [Fact]
    public async Task A_claim_asks_about_the_placeholders_other_receipts_and_its_namesakes()
    {
        var s = await ClaimedJohnAsync();

        var review = await ReviewAsync(s.Jordan);

        var claim = review.GetProperty("claims").EnumerateArray().Single();
        Assert.Equal(s.JaneInJordans, claim.GetProperty("claimer").GetProperty("contactId").GetInt64());
        Assert.Equal("Jane Doe", claim.GetProperty("claimer").GetProperty("displayName").GetString());
        Assert.Equal("John", claim.GetProperty("claimedAs").GetString());
        var placeholder = claim.GetProperty("placeholder");
        Assert.Equal(s.John, placeholder.GetProperty("contactId").GetInt64());
        Assert.Equal(2, placeholder.GetProperty("receiptCount").GetInt32());
        Assert.Equal(new[] { s.OtherJohn }, claim.GetProperty("sameName").EnumerateArray().Select(c => c.GetProperty("contactId").GetInt64()));
        // The Johns are the claim's question now, not a duplicates one too.
        Assert.Empty(review.GetProperty("duplicates").EnumerateArray());

        // Jane's own review asks her nothing about Jordan's book.
        Assert.Empty((await ReviewAsync(s.Jane)).GetProperty("claims").EnumerateArray());
    }

    [Fact]
    public async Task Confirming_one_merges_it_into_the_claimer_and_the_rest_stay_asked()
    {
        var s = await ClaimedJohnAsync();

        var merge = await api.As(s.Jordan).PostAsJsonAsync($"/api/contacts/{s.John}/merge", new { intoContactId = s.JaneInJordans });

        Assert.Equal(HttpStatusCode.OK, merge.StatusCode);
        Assert.Equal(3, await api.WithDbAsync(db => db.ReceiptMembers.CountAsync(m => m.ContactId == s.JaneInJordans)));
        var claim = (await ReviewAsync(s.Jordan)).GetProperty("claims").EnumerateArray().Single();
        Assert.Equal(JsonValueKind.Null, claim.GetProperty("placeholder").ValueKind);
        Assert.Equal(new[] { s.OtherJohn }, claim.GetProperty("sameName").EnumerateArray().Select(c => c.GetProperty("contactId").GetInt64()));
    }

    [Fact]
    public async Task Dismissing_stops_the_asking_and_hands_namesakes_back_to_duplicates()
    {
        var s = await ClaimedJohnAsync();
        var claimId = (await ReviewAsync(s.Jordan)).GetProperty("claims")[0].GetProperty("claimId").GetInt64();

        var response = await api.As(s.Jordan).PostAsync($"/api/contacts/claims/{claimId}/dismiss", null);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var review = await ReviewAsync(s.Jordan);
        Assert.Empty(review.GetProperty("claims").EnumerateArray());
        var dup = review.GetProperty("duplicates").EnumerateArray().Single();
        Assert.Equal(2, dup.GetProperty("contacts").GetArrayLength());
    }

    [Fact]
    public async Task Only_the_uploader_can_dismiss_a_claim()
    {
        var s = await ClaimedJohnAsync();
        var claimId = (await ReviewAsync(s.Jordan)).GetProperty("claims")[0].GetProperty("claimId").GetInt64();

        var response = await api.As(s.Jane).PostAsync($"/api/contacts/claims/{claimId}/dismiss", null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task A_placeholder_on_a_receipt_with_the_claimer_isnt_suggested()
    {
        var s = await ClaimedJohnAsync();
        var together = await _seed.ReceiptAsync(s.Jordan);
        await _seed.MemberAsync(together, s.OtherJohn);
        await _seed.MemberAsync(together, s.JaneInJordans);

        var claim = (await ReviewAsync(s.Jordan)).GetProperty("claims").EnumerateArray().Single();

        Assert.Empty(claim.GetProperty("sameName").EnumerateArray());
    }
}
