using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CostcoReceipts.Api.Authorization;
using Microsoft.EntityFrameworkCore;

namespace CostcoReceipts.Api.Tests;

[Collection(ApiCollection.Name)]
public class ClaimTests(ApiFactory api)
{
    private readonly Seed _seed = new(api);

    /// <summary>Jordan's receipt with John on it as a placeholder, and a link to it.</summary>
    private async Task<(string Jordan, string ReceiptId, long JohnId, long MemberId, string Token)> ReceiptWithJohnAsync(
        string role = ReceiptRoles.Editor)
    {
        var jordan = await _seed.UserAsync("Jordan");
        var receiptId = await _seed.ReceiptAsync(jordan);
        var john = await _seed.PlaceholderAsync(jordan, "John");
        var member = await _seed.MemberAsync(receiptId, john, role);
        var token = await _seed.LinkAsync(receiptId, jordan);
        return (jordan, receiptId, john, member, token);
    }

    [Fact]
    public async Task A_claim_moves_the_spot_to_the_claimer_and_introduces_them_both_ways()
    {
        var (jordan, receiptId, john, member, token) = await ReceiptWithJohnAsync();
        var item = await _seed.ItemAsync(receiptId, member);
        var jane = await _seed.UserAsync("Jane Doe");

        var response = await api.As(jane).ClaimAsync(token, member);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(receiptId, body.GetProperty("receiptId").GetString());

        await api.WithDbAsync(async db =>
        {
            var m = await db.ReceiptMembers.Include(x => x.Contact).SingleAsync(x => x.Id == member);
            // Jordan's contact for Jane, labelled with the name Jordan gave the spot.
            Assert.Equal(jane, m.Contact.UserId);
            Assert.Equal(jordan, m.Contact.OwnerUserId);
            Assert.Equal("John", m.Contact.DisplayName);
            // Jane has Jordan in hers.
            Assert.True(await db.Contacts.AnyAsync(c => c.OwnerUserId == jane && c.UserId == jordan));
            // Same membership, so the items came along.
            Assert.True(await db.ReceiptItemAssignments.AnyAsync(a => a.ReceiptItemId == item && a.ReceiptMemberId == member));

            var claim = await db.ReceiptMemberClaims.SingleAsync(c => c.ReceiptMemberId == member);
            Assert.Equal(jane, claim.ClaimedByUserId);
            Assert.Equal("John", claim.PlaceholderName);
            Assert.NotNull(claim.ReceiptShareId);
            // John was on no other receipts, so he's gone, and the claim keeps his name.
            Assert.False(await db.Contacts.AnyAsync(c => c.ContactId == john));
            Assert.Null(claim.PlaceholderContactId);
        });

        // Jane is in now, as herself, joined as John.
        var members = await api.As(jane).GetFromJsonAsync<JsonElement>($"/api/receipts/receipt/{receiptId}/members");
        var row = members.EnumerateArray().Single(x => x.GetProperty("id").GetInt64() == member);
        Assert.Equal("Jane Doe", row.GetProperty("displayName").GetString());
        Assert.Equal("John", row.GetProperty("claimedAs").GetString());

        var shares = await api.As(jordan).GetFromJsonAsync<JsonElement>($"/api/receipts/receipt/{receiptId}/shares");
        Assert.Equal(1, shares[0].GetProperty("claimCount").GetInt32());
    }

    [Fact]
    public async Task A_claim_leaves_the_placeholder_on_the_uploaders_other_receipts()
    {
        var (jordan, _, john, member, token) = await ReceiptWithJohnAsync();
        var other = await _seed.ReceiptAsync(jordan);
        var otherMember = await _seed.MemberAsync(other, john);
        var jane = await _seed.UserAsync("Jane");

        Assert.Equal(HttpStatusCode.OK, (await api.As(jane).ClaimAsync(token, member)).StatusCode);

        await api.WithDbAsync(async db =>
        {
            var m = await db.ReceiptMembers.SingleAsync(x => x.Id == otherMember);
            Assert.Equal(john, m.ContactId);
            Assert.Equal(john, (await db.ReceiptMemberClaims.SingleAsync(c => c.ReceiptMemberId == member)).PlaceholderContactId);
        });
    }

    [Fact]
    public async Task A_placeholder_made_an_owner_is_claimed_as_an_editor()
    {
        var (_, _, _, member, token) = await ReceiptWithJohnAsync(ReceiptRoles.Owner);
        var jane = await _seed.UserAsync("Jane");

        Assert.Equal(HttpStatusCode.OK, (await api.As(jane).ClaimAsync(token, member)).StatusCode);

        var role = await api.WithDbAsync(db => db.ReceiptMembers.Where(m => m.Id == member).Select(m => m.Role).SingleAsync());
        Assert.Equal(ReceiptRoles.Editor, role);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_expired_or_deactivated_link_claims_nothing(bool expired)
    {
        var jordan = await _seed.UserAsync("Jordan");
        var receiptId = await _seed.ReceiptAsync(jordan);
        var member = await _seed.MemberAsync(receiptId, await _seed.PlaceholderAsync(jordan, "John"));
        var token = expired
            ? await _seed.LinkAsync(receiptId, jordan, expiresIn: TimeSpan.FromDays(-1))
            : await _seed.LinkAsync(receiptId, jordan, active: false);
        var jane = await _seed.UserAsync("Jane");

        var response = await api.As(jane).ClaimAsync(token, member);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.False(await api.WithDbAsync(db => db.ReceiptMemberClaims.AnyAsync(c => c.ReceiptMemberId == member)));
    }

    [Fact]
    public async Task Someone_already_on_the_receipt_cant_claim_another_spot()
    {
        var (jordan, _, _, member, token) = await ReceiptWithJohnAsync();

        var response = await api.As(jordan).ClaimAsync(token, member);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("You're already on this receipt.", await response.ErrorAsync());
    }

    [Fact]
    public async Task A_spot_with_an_account_behind_it_cant_be_claimed()
    {
        var (jordan, receiptId, _, _, token) = await ReceiptWithJohnAsync();
        var jordansSpot = await api.WithDbAsync(db =>
            db.ReceiptMembers.Where(m => m.ReceiptId == receiptId && m.Contact.UserId == jordan).Select(m => m.Id).SingleAsync());
        var jane = await _seed.UserAsync("Jane");

        var response = await api.As(jane).ClaimAsync(token, jordansSpot);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task A_link_only_claims_spots_on_its_own_receipt()
    {
        var (jordan, _, _, _, token) = await ReceiptWithJohnAsync();
        var elsewhere = await _seed.ReceiptAsync(jordan);
        var otherSpot = await _seed.MemberAsync(elsewhere, await _seed.PlaceholderAsync(jordan, "Sam"));
        var jane = await _seed.UserAsync("Jane");

        var response = await api.As(jane).ClaimAsync(token, otherSpot);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Claiming_needs_an_account()
    {
        var (_, _, _, member, token) = await ReceiptWithJohnAsync();

        var response = await api.As(null).ClaimAsync(token, member);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    /// <summary>
    /// Two people claiming one spot at once: exactly one gets it. Run a few
    /// times over, since a single run may not overlap at all.
    /// </summary>
    [Fact]
    public async Task Of_two_concurrent_claims_of_one_spot_only_one_wins()
    {
        for (var round = 0; round < 8; round++)
        {
            var (_, _, _, member, token) = await ReceiptWithJohnAsync();
            var jane = await _seed.UserAsync("Jane");
            var priya = await _seed.UserAsync("Priya");
            var (a, b) = (api.As(jane), api.As(priya));

            var responses = await Task.WhenAll(a.ClaimAsync(token, member), b.ClaimAsync(token, member));

            var codes = responses.Select(r => r.StatusCode).OrderBy(c => c).ToList();
            Assert.Equal(new[] { HttpStatusCode.OK, HttpStatusCode.Conflict }, codes);
            var winner = responses[0].StatusCode == HttpStatusCode.OK ? jane : priya;
            await api.WithDbAsync(async db =>
            {
                Assert.Equal(winner, await db.ReceiptMembers.Where(m => m.Id == member).Select(m => m.Contact.UserId).SingleAsync());
                Assert.Equal(winner, (await db.ReceiptMemberClaims.SingleAsync(c => c.ReceiptMemberId == member)).ClaimedByUserId);
            });
        }
    }

    [Fact]
    public async Task One_person_claiming_two_spots_at_once_gets_one()
    {
        for (var round = 0; round < 8; round++)
        {
            var (jordan, receiptId, _, john, token) = await ReceiptWithJohnAsync();
            var sam = await _seed.MemberAsync(receiptId, await _seed.PlaceholderAsync(jordan, "Sam"));
            var jane = await _seed.UserAsync("Jane");
            var client = api.As(jane);

            var responses = await Task.WhenAll(client.ClaimAsync(token, john), client.ClaimAsync(token, sam));

            Assert.Equal(new[] { HttpStatusCode.OK, HttpStatusCode.Conflict }, responses.Select(r => r.StatusCode).OrderBy(c => c).ToList());
            var held = await api.WithDbAsync(db =>
                db.ReceiptMembers.CountAsync(m => m.ReceiptId == receiptId && m.Contact.UserId == jane));
            Assert.Equal(1, held);
        }
    }

    [Fact]
    public async Task The_shared_view_says_who_has_joined_and_which_spot_is_the_uploaders()
    {
        var (jordan, receiptId, _, member, token) = await ReceiptWithJohnAsync();
        var jordansSpot = await api.WithDbAsync(db =>
            db.ReceiptMembers.Where(m => m.ReceiptId == receiptId && m.Contact.UserId == jordan).Select(m => m.Id).SingleAsync());

        var view = await api.As(null).GetFromJsonAsync<JsonElement>($"/api/receipts/shared/{token}");

        Assert.Equal(jordansSpot, view.GetProperty("ownerMemberId").GetInt64());
        var joined = view.GetProperty("members").EnumerateArray()
            .ToDictionary(m => m.GetProperty("id").GetInt64(), m => m.GetProperty("hasJoined").GetBoolean());
        Assert.True(joined[jordansSpot]);
        Assert.False(joined[member]);
    }

    [Fact]
    public async Task Removing_a_claimed_member_keeps_the_record_of_the_claim()
    {
        var (jordan, receiptId, _, member, token) = await ReceiptWithJohnAsync();
        var jane = await _seed.UserAsync("Jane");
        Assert.Equal(HttpStatusCode.OK, (await api.As(jane).ClaimAsync(token, member)).StatusCode);

        var removed = await api.As(jordan).DeleteAsync($"/api/receipts/receipt/{receiptId}/members/{member}");

        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        var claim = await api.WithDbAsync(db => db.ReceiptMemberClaims.SingleAsync(c => c.ReceiptId == receiptId));
        Assert.Null(claim.ReceiptMemberId);
        Assert.Equal(jane, claim.ClaimedByUserId);
    }

    [Fact]
    public async Task Deleting_a_receipt_takes_its_claims_with_it()
    {
        var (_, receiptId, _, member, token) = await ReceiptWithJohnAsync();
        var jane = await _seed.UserAsync("Jane");
        Assert.Equal(HttpStatusCode.OK, (await api.As(jane).ClaimAsync(token, member)).StatusCode);

        // The FKs alone, without the image delete the endpoint also does:
        // members and links cascade with the receipt and null the claim out,
        // while the claim itself cascades too.
        await api.WithDbAsync(db => db.Receipts.Where(r => r.ReceiptId == receiptId).ExecuteDeleteAsync());

        Assert.False(await api.WithDbAsync(db => db.ReceiptMemberClaims.AnyAsync(c => c.ReceiptId == receiptId)));
    }
}
