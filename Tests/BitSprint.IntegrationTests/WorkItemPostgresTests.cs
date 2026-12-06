using System.Net;
using System.Text.RegularExpressions;
using BitSprint.Data;
using BitSprint.Models;
using BitSprint.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;
using AccountFixture = BitSprint.IntegrationTests.FoundationTestHost.AccountFixture;

namespace BitSprint.IntegrationTests;

[Collection(FoundationTestHost.LivePostgresCollection)]
public sealed class WorkItemPostgresTests : IAsyncLifetime
{
    private readonly CaptureEmailSender mail = new();
    private readonly string password = $"W!{Guid.NewGuid():N}x9";
    private readonly List<Guid> createdWorkItemIds = [];
    private FoundationTestHost host = null!;

    public async Task InitializeAsync()
    {
        host = await FoundationTestHost.CreateAsync(configureTestServices: services =>
        {
            services.RemoveAll<IEmailSender<ApplicationUser>>();
            services.AddSingleton<IEmailSender<ApplicationUser>>(mail);
        });
    }

    public async Task DisposeAsync()
    {
        if (host is null)
        {
            return;
        }

        try
        {
            if (createdWorkItemIds.Count > 0)
            {
                await using var scope = host.Services.CreateAsyncScope();
                var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PostgresIdentityDbContext>>();
                await using var db = await dbFactory.CreateDbContextAsync();
                await db.WorkItems
                    .Where(item => createdWorkItemIds.Contains(item.Id))
                    .ExecuteDeleteAsync();
            }
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task ProjectAndAssignmentCrudFilterOrderingAndDateOnlySurviveRestart()
    {
        var ownerAccount = host.NewAccount();
        using var client = host.CreateClient();
        var ownerId = await RegisterAndConfirmAccountAsync(client, ownerAccount);

        WorkItemSummary project;
        WorkItemSummary assignment;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<WorkItemService>();

            var createProject = await service.CreateAsync(
                ownerId,
                new WorkItemInput("  CSIT321 Final Project  ", WorkItemType.Project, "  Build BitSprint MVP  ", new DateOnly(2026, 12, 11)));
            Assert.Equal(WorkItemOperationStatus.Success, createProject.Status);
            project = createProject.Value!;
            createdWorkItemIds.Add(project.Id);

            await Task.Delay(25);
            var createAssignment = await service.CreateAsync(
                ownerId,
                new WorkItemInput("Database Lab 2", WorkItemType.Assignment, "   ", null));
            Assert.Equal(WorkItemOperationStatus.Success, createAssignment.Status);
            assignment = createAssignment.Value!;
            createdWorkItemIds.Add(assignment.Id);
        }

        // Simulate an application restart with a fresh FoundationTestHost & NpgsqlDataSource
        await using var restartedHost = await FoundationTestHost.CreateAsync(configureTestServices: services =>
        {
            services.RemoveAll<IEmailSender<ApplicationUser>>();
            services.AddSingleton<IEmailSender<ApplicationUser>>(new CaptureEmailSender());
        });

        await using var restartedScope = restartedHost.Services.CreateAsyncScope();
        var restartedService = restartedScope.ServiceProvider.GetRequiredService<WorkItemService>();

        var allResult = await restartedService.ListAsync(ownerId);
        Assert.Equal(WorkItemOperationStatus.Success, allResult.Status);
        Assert.Equal(2, allResult.Value!.Count);
        Assert.Equal(assignment.Id, allResult.Value[0].Id);
        Assert.Equal(project.Id, allResult.Value[1].Id);
        Assert.Equal("CSIT321 Final Project", allResult.Value[1].Title);
        Assert.Equal("Build BitSprint MVP", allResult.Value[1].Description);
        Assert.Equal(new DateOnly(2026, 12, 11), allResult.Value[1].DueDate);
        Assert.Null(allResult.Value[0].Description);
        Assert.Null(allResult.Value[0].DueDate);

        var projectsOnly = await restartedService.ListAsync(ownerId, WorkItemType.Project);
        Assert.Single(projectsOnly.Value!);
        Assert.Equal(project.Id, projectsOnly.Value![0].Id);

        var assignmentsOnly = await restartedService.ListAsync(ownerId, WorkItemType.Assignment);
        Assert.Single(assignmentsOnly.Value!);
        Assert.Equal(assignment.Id, assignmentsOnly.Value![0].Id);

        var updated = await restartedService.UpdateAsync(
            ownerId,
            project.Id,
            new WorkItemInput("CSIT321 Capstone", WorkItemType.Project, "Updated scope", new DateOnly(2026, 12, 18)));
        Assert.Equal(WorkItemOperationStatus.Success, updated.Status);
        Assert.Equal("CSIT321 Capstone", updated.Value!.Title);
        Assert.Equal(new DateOnly(2026, 12, 18), updated.Value.DueDate);
        Assert.True(updated.Value.UpdatedAtUtc >= project.UpdatedAtUtc);

        var deleted = await restartedService.DeleteAsync(ownerId, assignment.Id);
        Assert.Equal(WorkItemOperationStatus.Success, deleted.Status);
        Assert.True(deleted.Value);
        createdWorkItemIds.Remove(assignment.Id);

        var postDeleteList = await restartedService.ListAsync(ownerId);
        Assert.Single(postDeleteList.Value!);
        Assert.Equal(project.Id, postDeleteList.Value![0].Id);

        var getDeleted = await restartedService.GetByIdAsync(ownerId, assignment.Id);
        Assert.Equal(WorkItemOperationStatus.NotFound, getDeleted.Status);
    }

    [Fact]
    public async Task TwoAccountsStayIsolatedAndPostgresConstraintsAndOutageHandlingWork()
    {
        var accountA = host.NewAccount();
        var accountB = host.NewAccount();
        using var clientA = host.CreateClient();
        using var clientB = host.CreateClient();
        var ownerA = await RegisterAndConfirmAccountAsync(clientA, accountA);
        var ownerB = await RegisterAndConfirmAccountAsync(clientB, accountB);

        WorkItemSummary itemA;
        WorkItemSummary itemB;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<WorkItemService>();
            itemA = (await service.CreateAsync(ownerA, new WorkItemInput("Account A Thesis", WorkItemType.Project, "Private A", new DateOnly(2026, 12, 11)))).Value!;
            createdWorkItemIds.Add(itemA.Id);
            itemB = (await service.CreateAsync(ownerB, new WorkItemInput("Account B Homework", WorkItemType.Assignment, "Private B", null))).Value!;
            createdWorkItemIds.Add(itemB.Id);
        }

        await using (var scope = host.Services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<WorkItemService>();

            var listB = await service.ListAsync(ownerB);
            Assert.Single(listB.Value!);
            Assert.Equal(itemB.Id, listB.Value![0].Id);

            var missingId = Guid.NewGuid();
            var crossGet = await service.GetByIdAsync(ownerB, itemA.Id);
            var missingGet = await service.GetByIdAsync(ownerB, missingId);
            Assert.Equal(WorkItemOperationStatus.NotFound, crossGet.Status);
            Assert.Equal(missingGet.ErrorMessage, crossGet.ErrorMessage);

            var crossUpdate = await service.UpdateAsync(ownerB, itemA.Id, new WorkItemInput("Tampered", WorkItemType.Assignment, null, null));
            Assert.Equal(WorkItemOperationStatus.NotFound, crossUpdate.Status);

            var crossDelete = await service.DeleteAsync(ownerB, itemA.Id);
            Assert.Equal(WorkItemOperationStatus.NotFound, crossDelete.Status);

            var verifyA = await service.GetByIdAsync(ownerA, itemA.Id);
            Assert.Equal(WorkItemOperationStatus.Success, verifyA.Status);
            Assert.Equal("Account A Thesis", verifyA.Value!.Title);
            Assert.Equal("Private A", verifyA.Value.Description);

            // Verify PostgreSQL CHECK constraint and ON DELETE RESTRICT FK at the database layer
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<PostgresIdentityDbContext>>();
            await using (var db = await dbFactory.CreateDbContextAsync())
            {
                db.WorkItems.Add(new WorkItem
                {
                    Id = Guid.CreateVersion7(),
                    OwnerId = ownerA,
                    Title = "   ",
                    Type = WorkItemType.Project,
                    CreatedAtUtc = DateTimeOffset.UtcNow,
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                });
                var checkEx = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
                var pgCheck = Assert.IsType<PostgresException>(checkEx.InnerException);
                Assert.Equal(PostgresErrorCodes.CheckViolation, pgCheck.SqlState);
            }

            await using (var db = await dbFactory.CreateDbContextAsync())
            {
                var userA = await db.Users.SingleAsync(u => u.Id == ownerA);
                db.Users.Remove(userA);
                var fkEx = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
                var pgFk = Assert.IsType<PostgresException>(fkEx.InnerException);
                Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, pgFk.SqlState);
            }
        }

        // Verify StorageUnavailable handling leaves real data intact
        await host.WithStorageUnavailableAsync(async (_, outageServices) =>
        {
            await using var outageScope = outageServices.CreateAsyncScope();
            var outageService = outageScope.ServiceProvider.GetRequiredService<WorkItemService>();
            var outageList = await outageService.ListAsync(ownerA);
            Assert.Equal(WorkItemOperationStatus.StorageUnavailable, outageList.Status);
            Assert.DoesNotContain("storage-unavailable.invalid", outageList.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("offline", outageList.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        });
    }

    private async Task<string> RegisterAndConfirmAccountAsync(HttpClient client, AccountFixture fixture)
    {
        host.TrackSignup(fixture);
        using var registerResponse = await PostFormAsync(client, "/Account/Register", "register", new()
        {
            ["Input.Email"] = fixture.Email,
            ["Input.UserName"] = fixture.Alias,
            ["Input.Password"] = password,
            ["Input.ConfirmPassword"] = password,
        });
        Assert.Equal(HttpStatusCode.Redirect, registerResponse.StatusCode);

        var confirmLink = mail.LastConfirmationLink;
        Assert.NotNull(confirmLink);
        using var confirmGet = await client.GetAsync(confirmLink!.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, confirmGet.StatusCode);

        await using var scope = host.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByEmailAsync(fixture.Email);
        Assert.NotNull(user);
        Assert.True(user!.EmailConfirmed);
        return user.Id;
    }

    private static async Task<HttpResponseMessage> PostFormAsync(
        HttpClient client, string path, string handler, Dictionary<string, string> fields)
    {
        using var get = await client.GetAsync(path);
        var html = await get.Content.ReadAsStringAsync();
        var match = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"(?<token>[^\"]+)\"");
        if (match.Success)
        {
            fields["__RequestVerificationToken"] = WebUtility.HtmlDecode(match.Groups["token"].Value);
        }

        fields["_handler"] = handler;
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new FormUrlEncodedContent(fields),
        };
        request.Headers.Add("Origin", "https://localhost");
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        return await client.SendAsync(request);
    }

    private sealed class CaptureEmailSender : IEmailSender<ApplicationUser>
    {
        public Uri? LastConfirmationLink { get; private set; }

        public Task SendConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink)
        {
            LastConfirmationLink = new Uri(WebUtility.HtmlDecode(confirmationLink));
            return Task.CompletedTask;
        }

        public Task SendPasswordResetLinkAsync(ApplicationUser user, string email, string resetLink) => Task.CompletedTask;
        public Task SendPasswordResetCodeAsync(ApplicationUser user, string email, string resetCode) => Task.CompletedTask;
    }
}
