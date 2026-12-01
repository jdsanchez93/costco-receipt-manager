using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CostcoReceipts.Api.Authorization;
using Microsoft.EntityFrameworkCore;

namespace CostcoReceipts.Api.Tests;

[Collection(ApiCollection.Name)]
public class UnlinkTests(ApiFactory api)
{
    private readonly Seed _seed = new(api);

    private static string UnlinkUrl(string receiptId, long memberId) =>
        $"/api/receipts/receipt/{receiptId}/members/{memberId}/unlink";

    [Fact]
    public async Task Unlinking_puts_the_spot_back_on_the_placeholder_with_its_role_and_items()
    {
        var jordan = await _seed.UserAsync("Jordan");
        var receiptId = await _seed.ReceiptAsync(jordan);
        var other = await _seed.ReceiptAsync(jordan);
        var john = await _seed.PlaceholderAsync(jordan, "John");
        var member = await _seed.MemberAsync(receiptId, john);
        await _seed.MemberAsync(other, john); // keeps John in the book through the claim
        var token = await _seed.LinkAsync(receiptId, jordan);
        var jane = await _seed.UserAsync("Jane");
        Assert.Equal(HttpStatusCode.OK, (await api.As(jane).ClaimAsync(token, member)).StatusCode);
        var item = await _seed.ItemAsync(receiptId, member);
        await api.As(jordan).PutAsJsonAsync($"/api/receipts/receipt/{receiptId}/members/{member}/role", new { role = ReceiptRoles.Owner });

        var response = await api.As(jordan).PostAsync(UnlinkUrl(receiptId, member), null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("John", body.GetProperty("member").GetProperty("displayName").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("member").GetProperty("claimedAs").ValueKind);
        await api.WithDbAsync(async db =>
        {
            var m = await db.ReceiptMembers.SingleAsync(x => x.Id == member);
            Assert.Equal(john, m.ContactId);
            Assert.Equal(ReceiptRoles.Owner, m.Role);
            Assert.True(await db.ReceiptItemAssignments.AnyAsync(a => a.ReceiptItemId == item && a.ReceiptMemberId == member));
            Assert.NotNull((await db.ReceiptMemberClaims.SingleAsync(c => c.ReceiptMemberId == member)).UnlinkedAt);
            // Nothing came of the introduction, so it's undone both ways.
            Assert.False(await db.Contacts.AnyAsync(c => c.OwnerUserId == jordan && c.UserId == jane));
            Assert.False(await db.Contacts.AnyAsync(c => c.OwnerUserId == jane && c.UserId == jordan));
        });

        var shares = await api.As(jordan).GetFromJsonAsync<JsonElement>($"/api/receipts/receipt/{receiptId}/shares");
        Assert.Equal(0, shares[0].GetProperty("claimCount").GetInt32());
    }

    [Fact]
    public async Task Unlinking_keeps_the_introduction_when_they_share_another_receipt()
    {
        var jordan = await _seed.UserAsync("Jordan");
        var receiptId = await _seed.ReceiptAsync(jordan);
        var member = await _seed.MemberAsync(receiptId, await _seed.PlaceholderAsync(jordan, "John"));
        var token = await _seed.LinkAsync(receiptId, jordan);
        var jane = await _seed.UserAsync("Jane");
        Assert.Equal(HttpStatusCode.OK, (await api.As(jane).ClaimAsync(token, member)).StatusCode);
        var janeInJordans = await api.WithDbAsync(db =>
            db.Contacts.Where(c => c.OwnerUserId == jordan && c.UserId == jane).Select(c => c.ContactId).SingleAsync());
        var later = await _seed.ReceiptAsync(jordan);
        var add = await api.As(jordan).PostAsJsonAsync($"/api/receipts/receipt/{later}/members", new { contactId = janeInJordans });
        Assert.Equal(HttpStatusCode.Created, add.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await api.As(jordan).PostAsync(UnlinkUrl(receiptId, member), null)).StatusCode);

        // Both ways, though Jordan is on nothing in Jane's book: it was mutual.
        Assert.True(await api.WithDbAsync(db => db.Contacts.AnyAsync(c => c.ContactId == janeInJordans)));
        Assert.True(await api.WithDbAsync(db => db.Contacts.AnyAsync(c => c.OwnerUserId == jane && c.UserId == jordan)));
    }

    [Fact]
    public async Task Unlinking_a_spot_whose_placeholder_is_gone_makes_a_new_one_with_its_name()
    {
        var jordan = await _seed.UserAsync("Jordan");
        var receiptId = await _seed.ReceiptAsync(jordan);
        var john = await _seed.PlaceholderAsync(jordan, "John");
        var member = await _seed.MemberAsync(receiptId, john);
        var token = await _seed.LinkAsync(receiptId, jordan);
        var jane = await _seed.UserAsync("Jane");
        Assert.Equal(HttpStatusCode.OK, (await api.As(jane).ClaimAsync(token, member)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await api.As(jordan).PostAsync(UnlinkUrl(receiptId, member), null)).StatusCode);

        await api.WithDbAsync(async db =>
        {
            var c = await db.ReceiptMembers.Where(m => m.Id == member).Select(m => m.Contact).SingleAsync();
            Assert.NotEqual(john, c.ContactId);
            Assert.Null(c.UserId);
            Assert.Equal(jordan, c.OwnerUserId);
            Assert.Equal("John", c.DisplayName);
        });
    }

    [Fact]
    public async Task Only_a_claimed_spot_can_be_unlinked()
    {
        var jordan = await _seed.UserAsync("Jordan");
        var receiptId = await _seed.ReceiptAsync(jordan);
        var member = await _seed.MemberAsync(receiptId, await _seed.PlaceholderAsync(jordan, "John"));

        var response = await api.As(jordan).PostAsync(UnlinkUrl(receiptId, member), null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task An_editor_cant_unlink()
    {
        var jordan = await _seed.UserAsync("Jordan");
        var receiptId = await _seed.ReceiptAsync(jordan);
        var member = await _seed.MemberAsync(receiptId, await _seed.PlaceholderAsync(jordan, "John"));
        var sam = await _seed.MemberAsync(receiptId, await _seed.PlaceholderAsync(jordan, "Sam"));
        var token = await _seed.LinkAsync(receiptId, jordan);
        var jane = await _seed.UserAsync("Jane");
        var priya = await _seed.UserAsync("Priya");
        Assert.Equal(HttpStatusCode.OK, (await api.As(jane).ClaimAsync(token, member)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.As(priya).ClaimAsync(token, sam)).StatusCode);

        var response = await api.As(priya).PostAsync(UnlinkUrl(receiptId, member), null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
