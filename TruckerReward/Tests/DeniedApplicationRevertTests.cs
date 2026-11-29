using BackEnd.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Http.Json;
using Xunit;

namespace TruckerReward.Tests;

public sealed class DeniedApplicationRevertTests
{
    [Fact]
    public async Task DeniedApplicationCanBeRevertedWhileWithAnotherSponsor()
    {
        await using var app = new TestApp();
        using var client = await app.Start(b => b.Logging.ClearProviders());
        using var db = app.Db();
        Company acme = new() { Name = "Acme" }, beta = new() { Name = "Beta" };
        db.Companies.AddRange(acme, beta);
        await db.SaveChangesAsync();
        var admin = NewUser("root", "admin");
        var amy = NewUser("amy", "driver");
        db.Users.AddRange(admin, amy);
        await db.SaveChangesAsync();
        var denied = new Application { ApplicantId = amy.Id, CompanyId = acme.Id, Status = "rejected", ReviewerReasoning = "No CDL", ApplicationTimestamp = DateTime.UtcNow };
        var accepted = new Application { ApplicantId = amy.Id, CompanyId = beta.Id, Status = "approved", ApplicationTimestamp = DateTime.UtcNow };
        db.Applications.AddRange(denied, accepted);
        db.AccountsCompanies.Add(new AccountsCompany { AccountId = amy.Id, CompanyId = beta.Id });
        await db.SaveChangesAsync();

        var listed = await client.GetFromJsonAsync<List<ApplicationListing>>($"/users/{admin.Id}/applications/driver");
        Assert.True(listed!.Single(a => a.Id == denied.Id).CanRevert);

        var revert = await client.PostAsJsonAsync($"/users/{admin.Id}/applications/{denied.Id}/review",
            new { decision = "active", reasoning = "CDL sent" });
        Assert.Equal(HttpStatusCode.OK, revert.StatusCode);
        db.ChangeTracker.Clear();
        Assert.Equal("active", (await db.Applications.SingleAsync(a => a.Id == denied.Id)).Status);
    }

    [Fact]
    public async Task DeniedApplicationStaysWhenThatSponsorHasAnotherOpenOne()
    {
        await using var app = new TestApp();
        using var client = await app.Start(b => b.Logging.ClearProviders());
        using var db = app.Db();
        var acme = new Company { Name = "Acme" };
        db.Companies.Add(acme);
        await db.SaveChangesAsync();
        var admin = NewUser("root", "admin");
        var amy = NewUser("amy", "driver");
        db.Users.AddRange(admin, amy);
        await db.SaveChangesAsync();
        var denied = new Application { ApplicantId = amy.Id, CompanyId = acme.Id, Status = "rejected", ReviewerReasoning = "No CDL", ApplicationTimestamp = DateTime.UtcNow };
        var reapplied = new Application { ApplicantId = amy.Id, CompanyId = acme.Id, Status = "active", ApplicationTimestamp = DateTime.UtcNow };
        db.Applications.AddRange(denied, reapplied);
        await db.SaveChangesAsync();

        var listed = await client.GetFromJsonAsync<List<ApplicationListing>>($"/users/{admin.Id}/applications/driver");
        Assert.False(listed!.Single(a => a.Id == denied.Id).CanRevert);

        var revert = await client.PostAsJsonAsync($"/users/{admin.Id}/applications/{denied.Id}/review",
            new { decision = "active", reasoning = "CDL sent" });
        Assert.Equal(HttpStatusCode.Conflict, revert.StatusCode);
        db.ChangeTracker.Clear();
        Assert.Equal("rejected", (await db.Applications.SingleAsync(a => a.Id == denied.Id)).Status);
    }

    private static User NewUser(string name, string role) => new()
    {
        Username = name, Email = name + "@example.com", UserType = role,
        Password = "hash", PhoneNumber = "", FirstName = name, LastName = "User", Address = ""
    };
}
