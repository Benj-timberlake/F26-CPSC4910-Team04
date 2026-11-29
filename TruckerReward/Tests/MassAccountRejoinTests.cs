using System.Net;
using System.Net.Http.Json;
using BackEnd.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace TruckerReward.Tests;

public sealed class MassAccountRejoinTests : IAsyncDisposable
{
    private readonly TestApp app = new();
    private HttpClient client = null!;

    private async Task<(int SponsorId, int CompanyId)> Start()
    {
        client = await app.Start();
        using var db = app.Db();
        var company = new Company { Name = "Sponsor Org" };
        db.Companies.Add(company);
        await db.SaveChangesAsync();
        var sponsor = new User
        {
            UserType = "sponsor", Username = "sponsor", FirstName = "Sue", LastName = "Test",
            Email = "sponsor@example.com", PhoneNumber = "", Address = ""
        };
        db.Users.Add(sponsor);
        await db.SaveChangesAsync();
        db.AccountsCompanies.Add(new AccountsCompany { AccountId = sponsor.Id, CompanyId = company.Id, CurrentCompanyViewed = true });
        await db.SaveChangesAsync();
        return (sponsor.Id, company.Id);
    }

    private Task<HttpResponseMessage> Upload(int sponsorId, string content) =>
        client.PostAsJsonAsync($"/users/{sponsorId}/mass-accounts", new { content });

    [Fact]
    public async Task RemovedDriverCanBeUploadedAgain()
    {
        var (sponsorId, companyId) = await Start();
        const string row = "D||Ava|Driver|ava.driver@example.com|100|Safe week";
        var first = await Upload(sponsorId, row);
        Assert.True(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());
        int avaId;
        using (var db = app.Db())
            avaId = await db.Users.Where(u => u.Username == "ava.driver").Select(u => u.Id).SingleAsync();

        var removed = await client.PostAsJsonAsync($"/users/{sponsorId}/points/drivers/{avaId}/remove", new { reason = "Left the company" });
        Assert.True(removed.IsSuccessStatusCode, await removed.Content.ReadAsStringAsync());
        app.Email.Sent.Clear();

        var again = await Upload(sponsorId, row);
        Assert.True(again.IsSuccessStatusCode, await again.Content.ReadAsStringAsync());
        Assert.Equal("Added back 1 existing account.", (await again.Content.ReadFromJsonAsync<ApiMessage>())!.Message);

        using var check = app.Db();
        Assert.Single(await check.Users.Where(u => u.Username == "ava.driver").ToListAsync());
        var membership = await check.AccountsCompanies.SingleAsync(m => m.AccountId == avaId);
        Assert.Equal(companyId, membership.CompanyId);
        Assert.True(membership.CurrentCompanyViewed);
        Assert.Equal(200, (await check.Users.SingleAsync(u => u.Id == avaId)).Points);
        Assert.DoesNotContain(app.Email.Sent, e => e.Body.Contains("password", StringComparison.OrdinalIgnoreCase) && e.Subject.Contains("account", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AccountsThatCantComeBackAreStillRefused()
    {
        var (sponsorId, _) = await Start();
        var first = await Upload(sponsorId, "D||Ava|Driver|ava.driver@example.com");
        Assert.True(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());

        var inOrg = await Upload(sponsorId, "D||Ava|Driver|ava.driver@example.com");
        Assert.Equal(HttpStatusCode.BadRequest, inOrg.StatusCode);
        Assert.Contains("is already in this organization", (await inOrg.Content.ReadFromJsonAsync<ApiMessage>())!.Message);

        var asSponsor = await Upload(sponsorId, "S||Ava|Driver|ava.driver@example.com");
        Assert.Equal(HttpStatusCode.BadRequest, asSponsor.StatusCode);
        Assert.Contains("can't be added back here", (await asSponsor.Content.ReadFromJsonAsync<ApiMessage>())!.Message);

        var otherPerson = await Upload(sponsorId, "D||Ava|Driver|ava.driver@other.com");
        Assert.Equal(HttpStatusCode.BadRequest, otherPerson.StatusCode);
        Assert.Contains("The username ava.driver is already taken.", (await otherPerson.Content.ReadFromJsonAsync<ApiMessage>())!.Message);
    }

    private sealed record ApiMessage(string? Message);

    public ValueTask DisposeAsync() => app.DisposeAsync();
}
