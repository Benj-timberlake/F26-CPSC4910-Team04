using System.Security.Cryptography;
using System.Text;
using BackEnd.Models;
using Microsoft.EntityFrameworkCore;

public static class MassAccountCreationEndpoints
{
    private const int MaxFileBytes = 1_000_000;
    private const int MaxAccountsPerFile = 100;

    public static void MapMassAccountCreationEndpoints(this WebApplication app)
    {
        app.MapPost("/users/{id:int}/mass-accounts", CreateAccounts);
    }

    private static async Task<IResult> CreateAccounts(
        int id, MassAccountCreationRequest request, AppDbContext db, Notifications notifications, TimeProvider clock)
    {
        var actor = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(user => user.Id == id && user.Status == User.Active);
        if (actor is null || actor.UserType is not (AuthEndpoints.Admin or AuthEndpoints.Sponsor))
            return Results.StatusCode(StatusCodes.Status403Forbidden);

        var sponsorCompanyId = actor.UserType == AuthEndpoints.Sponsor
            ? await CompanyMembershipQueries.FirstCompanyId(db, actor.Id)
            : null;
        if (actor.UserType == AuthEndpoints.Sponsor && sponsorCompanyId is null)
            return Results.BadRequest(new { message = "You must belong to an organization to add users as a sponsor." });

        if (string.IsNullOrWhiteSpace(request.Content))
            return Results.BadRequest(new { message = "Choose a non-empty text file." });
        if (request.Content.Length > MaxFileBytes || Encoding.UTF8.GetByteCount(request.Content) > MaxFileBytes)
            return Results.BadRequest(new { message = "The text file must be no larger than 1 MB." });

        var rows = new List<MassAccountRow>();
        var organizationNames = new List<OrganizationRow>();
        var errors = new List<string>();
        var lines = request.Content.Split('\n');
        var accountLines = 0;
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index].TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var firstSeparator = line.IndexOf('|');
            var lineType = firstSeparator < 0 ? line.Trim() : line[..firstSeparator].Trim();
            if (lineType == "O")
            {
                if (actor.UserType != AuthEndpoints.Admin)
                {
                    errors.Add($"Line {index + 1}: Only administrators can create organizations.");
                    continue;
                }

                var organizationFields = line.Split('|');
                var organizationName = organizationFields.Length == 2 ? organizationFields[1].Trim() : "";
                if (organizationFields.Length != 2 || organizationName.Length is 0 or > 255)
                {
                    errors.Add($"Line {index + 1}: Organization rows must use O|name with a name of 1 to 255 characters.");
                    continue;
                }
                organizationNames.Add(new OrganizationRow(index + 1, organizationName));
                continue;
            }

            accountLines++;
            if (accountLines > MaxAccountsPerFile)
            {
                errors.Add($"Line {index + 1}: A file can contain at most {MaxAccountsPerFile} accounts.");
                break;
            }

            var fields = line.Split('|', 7);
            if (fields.Length is < 5 or > 7)
            {
                errors.Add($"Line {index + 1}: Expected 5 to 7 pipe-separated fields.");
                continue;
            }

            var type = fields[0].Trim() switch
            {
                "D" => AuthEndpoints.Driver,
                "S" => AuthEndpoints.Sponsor,
                _ => null
            };
            if (type is null)
            {
                errors.Add($"Line {index + 1}: Type must be D or S.");
                continue;
            }

            var organization = fields[1].Trim();
            var firstName = fields[2].Trim();
            var lastName = fields[3].Trim();
            var email = fields[4].Trim();
            var pointsText = fields.Length > 5 ? fields[5].Trim() : "";
            var reason = fields.Length > 6 ? fields[6].Trim() : "";
            var validRow = true;
            if (actor.UserType == AuthEndpoints.Admin && organization.Length == 0)
            {
                errors.Add($"Line {index + 1}: Organization name is required.");
                validRow = false;
            }
            if (actor.UserType == AuthEndpoints.Sponsor && organization.Length != 0)
            {
                errors.Add($"Line {index + 1}: Leave organization blank when uploading as a sponsor; your organization will be used.");
                validRow = false;
            }
            if (firstName.Length is 0 or > 100 || lastName.Length is 0 or > 100)
            {
                errors.Add($"Line {index + 1}: First and last names are required and must be 100 characters or fewer.");
                validRow = false;
            }
            var validEmail = email.Length is > 0 and <= 255
                && email.Contains('@')
                && System.Net.Mail.MailAddress.TryCreate(email, out var parsedEmail)
                && string.Equals(parsedEmail.Address, email, StringComparison.OrdinalIgnoreCase);
            if (!validEmail)
            {
                errors.Add($"Line {index + 1}: Enter a valid email address of 255 characters or fewer.");
                validRow = false;
            }
            var hasPoints = pointsText.Length > 0;
            var validPoints = !hasPoints || (int.TryParse(pointsText, out var points)
                && points >= 0 && points <= PointsEndpoints.MaxChange);
            if (!validPoints)
            {
                errors.Add($"Line {index + 1}: Points must be a whole number from 0 to {PointsEndpoints.MaxChange:N0} when provided.");
                validRow = false;
            }
            if (hasPoints && (reason.Length == 0 || reason.Length > PointsEndpoints.MaxReasonLength))
            {
                errors.Add($"Line {index + 1}: A reason of 1 to {PointsEndpoints.MaxReasonLength} characters is required when points are provided.");
                validRow = false;
            }

            if (!validRow)
                continue;

            var username = email[..email.IndexOf('@')];
            if (username.Length is 0 or > 255)
            {
                errors.Add($"Line {index + 1}: The email address must have a username of 1 to 255 characters.");
                continue;
            }
            rows.Add(new MassAccountRow(index + 1, type, organization, username, firstName, lastName, email,
                hasPoints ? int.Parse(pointsText) : null, reason));
        }

        if (rows.Count == 0 && organizationNames.Count == 0 && errors.Count == 0)
            errors.Add("The text file does not contain any account or organization rows.");

        var duplicateOrganizationNames = organizationNames
            .GroupBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .SelectMany(group => group)
            .ToList();
        foreach (var duplicate in duplicateOrganizationNames)
            errors.Add($"Line {duplicate.Line}: This organization name appears more than once in the file.");

        var accountOrganizationNames = actor.UserType == AuthEndpoints.Admin
            ? rows.Select(row => row.Organization).ToArray()
            : [];
        var normalizedOrganizationNames = organizationNames.Select(row => row.Name)
            .Concat(accountOrganizationNames)
            .Select(name => name.ToLowerInvariant())
            .Distinct()
            .ToArray();
        var existingOrganizationNames = await db.Companies.AsNoTracking()
            .Where(company => normalizedOrganizationNames.Contains(company.Name.ToLower()))
            .Select(company => new { company.Id, company.Name })
            .ToListAsync();
        foreach (var organization in organizationNames.Where(row => existingOrganizationNames
            .Any(company => string.Equals(company.Name, row.Name, StringComparison.OrdinalIgnoreCase))))
            errors.Add($"Line {organization.Line}: An organization named {organization.Name} already exists.");
        if (actor.UserType == AuthEndpoints.Admin)
        {
            foreach (var row in rows.Where(row =>
                !existingOrganizationNames.Any(company => string.Equals(company.Name, row.Organization, StringComparison.OrdinalIgnoreCase)) &&
                !organizationNames.Any(company => string.Equals(company.Name, row.Organization, StringComparison.OrdinalIgnoreCase))))
                errors.Add($"Line {row.Line}: Organization {row.Organization} must already exist or be created with an O|{row.Organization} line.");
        }

        var duplicateRows = new HashSet<int>();
        foreach (var group in rows.GroupBy(row => row.Username, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1))
            duplicateRows.UnionWith(group.Select(row => row.Line));
        foreach (var group in rows.GroupBy(row => row.Email, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1))
            duplicateRows.UnionWith(group.Select(row => row.Line));
        foreach (var row in rows.Where(row => duplicateRows.Contains(row.Line)))
            errors.Add($"Line {row.Line}: This username or email appears more than once in the file.");

        var usernames = rows.Select(row => row.Username).ToArray();
        var emails = rows.Select(row => row.Email).ToArray();
        var normalizedUsernames = usernames.Select(username => username.ToLowerInvariant()).ToArray();
        var normalizedEmails = emails.Select(email => email.ToLowerInvariant()).ToArray();
        var existingAccounts = await db.Users.AsNoTracking()
            .Where(user => normalizedUsernames.Contains(user.Username.ToLower()) || normalizedEmails.Contains(user.Email.ToLower()))
            .Select(user => new { user.Id, user.Username, user.Email, user.UserType, user.Status })
            .ToListAsync();
        // removing someone only drops their membership, so the same person in a file joins again
        var rejoining = new Dictionary<int, int>();
        foreach (var row in rows)
        {
            var same = existingAccounts.FirstOrDefault(user =>
                string.Equals(user.Username, row.Username, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(user.Email, row.Email, StringComparison.OrdinalIgnoreCase));
            if (same is not null && same.UserType == row.UserType && same.Status == User.Active)
            {
                var targetId = sponsorCompanyId ?? existingOrganizationNames
                    .FirstOrDefault(company => string.Equals(company.Name, row.Organization, StringComparison.OrdinalIgnoreCase))?.Id;
                var memberships = await db.AccountsCompanies.AsNoTracking()
                    .Where(membership => membership.AccountId == same.Id).Select(membership => membership.CompanyId).ToListAsync();
                if (targetId is int target && memberships.Contains(target))
                    errors.Add($"Line {row.Line}: {row.Email} is already in this organization.");
                else if (row.UserType == AuthEndpoints.Sponsor && memberships.Count > 0)
                    errors.Add($"Line {row.Line}: {row.Email} is already a sponsor with another organization.");
                else
                    rejoining[row.Line] = same.Id;
                continue;
            }
            if (same is not null)
            {
                errors.Add($"Line {row.Line}: {row.Email} already has an account that can't be added back here.");
                continue;
            }
            if (existingAccounts.Any(user => string.Equals(user.Username, row.Username, StringComparison.OrdinalIgnoreCase)))
                errors.Add($"Line {row.Line}: The username {row.Username} is already taken.");
            if (existingAccounts.Any(user => string.Equals(user.Email, row.Email, StringComparison.OrdinalIgnoreCase)))
                errors.Add($"Line {row.Line}: An account with {row.Email} already exists.");
        }

        if (errors.Count > 0)
            return Results.BadRequest(new { message = string.Join("\n", errors) });

        await using var transaction = await db.Database.BeginTransactionAsync();
        var organizations = organizationNames
            .Select(row => new Company { Name = row.Name })
            .ToList();
        db.Companies.AddRange(organizations);
        await db.SaveChangesAsync();

        var companyIds = existingOrganizationNames
            .GroupBy(company => company.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Id, StringComparer.OrdinalIgnoreCase);
        foreach (var company in organizations)
            companyIds.Add(company.Name, company.Id);

        var created = rows.Where(row => !rejoining.ContainsKey(row.Line)).Select(row =>
        {
            var user = new User
            {
                UserType = row.UserType,
                Username = row.Username,
                FirstName = row.FirstName,
                LastName = row.LastName,
                Email = row.Email,
                PhoneNumber = "",
                Address = "",
                Points = row.UserType == AuthEndpoints.Sponsor ? row.Points ?? 0 : 0
            };
            var password = GeneratePassword();
            user.Password = Passwords.Hash(user, password);
            int? historyCompanyId = sponsorCompanyId;
            if (sponsorCompanyId is int sponsorOrganizationId)
            {
                user.AccountsCompanies.Add(new AccountsCompany { CompanyId = sponsorOrganizationId, CurrentCompanyViewed = true });
            }
            else
            {
                var companyId = companyIds[row.Organization];
                user.AccountsCompanies.Add(new AccountsCompany { CompanyId = companyId, CurrentCompanyViewed = true });
                historyCompanyId = companyId;
            }
            return (User: user, Password: password, Row: row, HistoryCompanyId: historyCompanyId);
        }).ToList();

        db.Users.AddRange(created.Select(account => account.User));
        var rejoinIds = rejoining.Values.ToList();
        var rejoinUsers = await db.Users.Include(user => user.AccountsCompanies)
            .Where(user => rejoinIds.Contains(user.Id)).ToDictionaryAsync(user => user.Id);
        var rejoined = rows.Where(row => rejoining.ContainsKey(row.Line)).Select(row =>
        {
            var user = rejoinUsers[rejoining[row.Line]];
            var companyId = sponsorCompanyId ?? companyIds[row.Organization];
            user.AccountsCompanies.Add(new AccountsCompany { CompanyId = companyId, CurrentCompanyViewed = user.AccountsCompanies.Count == 0 });
            return (User: user, Password: "", Row: row, HistoryCompanyId: (int?)companyId);
        }).ToList();
        await db.SaveChangesAsync();
        foreach (var account in created.Concat(rejoined).Where(account => account.Row.UserType == AuthEndpoints.Driver &&
            account.Row.Points is > 0 && account.HistoryCompanyId is not null))
        {
            var history = new PointsHistory
            {
                UserId = account.User.Id,
                CompanyId = account.HistoryCompanyId!.Value,
                PointsDelta = account.Row.Points!.Value,
                Timestamp = clock.GetUtcNow().UtcDateTime
            };
            account.User.Points += account.Row.Points.Value;
            db.PointsHistory.Add(history);
            db.AuditHistories.Add(new AuditHistory
            {
                UserId = actor.Id,
                PointsHistory = history,
                Resoning = $"Reason: {account.Row.Reason.Trim().TrimEnd('.')}.",
            });
        }
        await db.SaveChangesAsync();
        await transaction.CommitAsync();

        foreach (var account in created)
        {
            await notifications.MassAccountCreated(account.User, account.Password);
            await notifications.AccountCreated(account.User);
        }
        foreach (var account in created.Concat(rejoined))
        {
            if (account.Row.UserType == AuthEndpoints.Driver && account.Row.Points is > 0 && account.HistoryCompanyId is int companyId)
                await notifications.PointsChanged(account.User, account.Row.Points.Value,
                    $"Reason: {account.Row.Reason.Trim().TrimEnd('.')}.", companyId, actor.Username);
        }

        var message = created.Count > 0 && organizations.Count > 0
            ? $"Added {created.Count} account{(created.Count == 1 ? "" : "s")} and {organizations.Count} organization{(organizations.Count == 1 ? "" : "s")}."
            : organizations.Count > 0
                ? $"Added {organizations.Count} organization{(organizations.Count == 1 ? "" : "s")}."
                : $"Added {created.Count} account{(created.Count == 1 ? "" : "s")}.";
        var back = $"{rejoined.Count} existing account{(rejoined.Count == 1 ? "" : "s")}";
        if (rejoined.Count > 0)
            message = created.Count == 0 && organizations.Count == 0
                ? $"Added back {back}."
                : $"{message.TrimEnd('.')}, and added back {back}.";
        return Results.Ok(new { message });
    }

    private static string GeneratePassword()
    {
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string lower = "abcdefghijkmnopqrstuvwxyz";
        const string digits = "23456789";
        const string special = "!#$%&*+-=?";
        const string all = upper + lower + digits + special;
        var password = new char[20];
        password[0] = upper[RandomNumberGenerator.GetInt32(upper.Length)];
        password[1] = lower[RandomNumberGenerator.GetInt32(lower.Length)];
        password[2] = digits[RandomNumberGenerator.GetInt32(digits.Length)];
        password[3] = special[RandomNumberGenerator.GetInt32(special.Length)];
        for (var i = 4; i < password.Length; i++)
            password[i] = all[RandomNumberGenerator.GetInt32(all.Length)];
        for (var i = password.Length - 1; i > 0; i--)
        {
            var swap = RandomNumberGenerator.GetInt32(i + 1);
            (password[i], password[swap]) = (password[swap], password[i]);
        }
        return new string(password);
    }

    private sealed record MassAccountRow(int Line, string UserType, string Organization, string Username,
        string FirstName, string LastName, string Email, int? Points, string Reason);
    private sealed record OrganizationRow(int Line, string Name);
}

public sealed record MassAccountCreationRequest(string? Content);
