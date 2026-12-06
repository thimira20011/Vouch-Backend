using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Vouch.Application.Common;
using Vouch.Application.Features.Matching;
using Vouch.Application.Features.Messaging;
using Vouch.Domain.Entities;
using Vouch.Domain.Enums;
using Vouch.Infrastructure.Persistence;
using Vouch.IntegrationTests.Infrastructure;

namespace Vouch.IntegrationTests;

[Collection("PostgreSQL")]
public sealed class MatchAcceptanceTests(PostgresFixture postgres) : IAsyncLifetime
{
    private VouchApiFactory _factory = null!;
    private Campus _campus = null!, _otherCampus = null!;
    private User _alice = null!, _bob = null!, _charlie = null!, _foreign = null!, _incubating = null!;
    private int _clientNumber;

    private DateTimeOffset Now => _factory.Clock.GetUtcNow();
    private DateOnly Today => DateOnly.FromDateTime(Now.UtcDateTime);

    private User Member(string name, Guid campusId, string domain = "@match.ac.lk", AccountStatus status = AccountStatus.Active) => new()
    {
        CampusId = campusId,
        Email = name + domain,
        FullName = name,
        PasswordHash = "unused",
        Faculty = "Science",
        Department = "Computing",
        AcademicYear = 2,
        Status = status,
        EmailVerifiedAt = Now,
        OnboardingCompletedAt = Now,
        DeepValues = ["Sincerity", "Curiosity"],
        IntellectualInterests = [IntellectualInterest.Science, IntellectualInterest.Philosophy],
        CreatedAt = Now.AddDays(-30)
    };

    public async Task InitializeAsync()
    {
        await postgres.Database.ResetDataAsync();
        _factory = new(postgres.Database.ConnectionString);
        await using var db = postgres.CreateContext();
        _campus = new Campus { Name = "Match Campus", Code = "MATCH", DomainPattern = "@match.ac.lk", IsSoftLaunchUnlocked = true };
        _otherCampus = new Campus { Name = "Foreign Campus", Code = "FOREIGN", DomainPattern = "@foreign.ac.lk", IsSoftLaunchUnlocked = true };
        db.Campuses.AddRange(_campus, _otherCampus);
        _alice = Member("alice", _campus.Id);
        _bob = Member("bob", _campus.Id);
        _charlie = Member("charlie", _campus.Id);
        _foreign = Member("foreign", _otherCampus.Id, "@foreign.ac.lk");
        _incubating = Member("incubating", _campus.Id, status: AccountStatus.InIncubation);
        db.Users.AddRange(_alice, _bob, _charlie, _foreign, _incubating);
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    private async Task<HttpClient> ClientAsync(User user)
    {
        var client = _factory.Client($"198.51.100.{Interlocked.Increment(ref _clientNumber)}");
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var session = new AuthSession { UserId = user.Id, ExpiresAt = Now.AddDays(30) };
        db.AuthSessions.Add(session);
        await db.SaveChangesAsync();
        var jwt = scope.ServiceProvider.GetRequiredService<Vouch.Application.Common.Interfaces.IJwtTokenService>()
            .GenerateToken(user, session.Id);
        client.DefaultRequestHeaders.Authorization = new("Bearer", jwt);
        return client;
    }

    private async Task<DailyMatch> SeedMatchAsync(User userA, User userB, DateOnly? cycleDate = null, MatchStatus status = MatchStatus.Pending)
    {
        await using var db = postgres.CreateContext();
        var match = new DailyMatch
        {
            CampusId = userA.CampusId,
            UserAId = userA.Id,
            UserBId = userB.Id,
            CycleDate = cycleDate ?? Today,
            CompatibilityScore = 0.85,
            SharedDeepValuesCount = 2,
            SharedInterestsCount = 2,
            TrustScoreDifferential = 0,
            Status = status,
            CreatedAt = Now
        };
        db.Matches.Add(match);
        await db.SaveChangesAsync();
        return match;
    }

    [Fact]
    public async Task FirstAcceptReturnsPendingSecondAcceptCreatesSingleMutualConversationAndRetriesAreIdempotent()
    {
        var match = await SeedMatchAsync(_alice, _bob);
        using var alice = await ClientAsync(_alice);
        using var bob = await ClientAsync(_bob);

        // Warm match cache before responding
        var before = await alice.GetFromJsonAsync<TodayConnectionResponse>("/api/matches/today");
        Assert.True(before!.HasMatch);
        Assert.Equal(MatchStatus.Pending, before.Match!.Status);
        Assert.Null(before.Match.ResultingConversationId);

        // 1. First accept -> Pending, no conversation created
        var firstHttp = await alice.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(true));
        Assert.Equal(HttpStatusCode.OK, firstHttp.StatusCode);
        Assert.Contains("no-store", firstHttp.Headers.CacheControl!.ToString());
        var first = await firstHttp.Content.ReadFromJsonAsync<RespondMatchResponse>();
        Assert.Equal(match.Id, first!.MatchId);
        Assert.Equal(MatchResponseState.Pending, first.State);
        Assert.Null(first.ConversationId);

        // 2. Repeated accept by first user -> still Pending, still zero conversations
        var repeatFirst = await (await alice.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(true)))
            .Content.ReadFromJsonAsync<RespondMatchResponse>();
        Assert.Equal(MatchResponseState.Pending, repeatFirst!.State);
        Assert.Null(repeatFirst.ConversationId);

        await using (var db = postgres.CreateContext())
            Assert.Equal(0, await db.Conversations.CountAsync());

        // 3. Second accept -> Mutual + single Conversation
        var second = await (await bob.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(true)))
            .Content.ReadFromJsonAsync<RespondMatchResponse>();
        Assert.Equal(match.Id, second!.MatchId);
        Assert.Equal(MatchResponseState.Mutual, second.State);
        Assert.NotNull(second.ConversationId);
        var conversationId = second.ConversationId!.Value;

        // 4. Retries by both participants return Mutual with the exact same conversation ID
        var aliceRetry = await (await alice.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(true)))
            .Content.ReadFromJsonAsync<RespondMatchResponse>();
        var bobRetry = await (await bob.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(true)))
            .Content.ReadFromJsonAsync<RespondMatchResponse>();
        Assert.Equal(MatchResponseState.Mutual, aliceRetry!.State);
        Assert.Equal(conversationId, aliceRetry.ConversationId);
        Assert.Equal(MatchResponseState.Mutual, bobRetry!.State);
        Assert.Equal(conversationId, bobRetry.ConversationId);

        // 5. Cannot retroactively reject an already mutually accepted match
        var rejectAfterMutual = await alice.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(false));
        Assert.Equal(HttpStatusCode.Conflict, rejectAfterMutual.StatusCode);

        // 6. Database holds exactly one linked conversation and match cache was invalidated
        await using (var db = postgres.CreateContext())
        {
            var conversations = await db.Conversations.AsNoTracking().ToListAsync();
            Assert.Single(conversations);
            Assert.Equal(conversationId, conversations[0].Id);
            Assert.Equal(match.Id, conversations[0].SourceMatchId);
            var storedMatch = await db.Matches.AsNoTracking().SingleAsync(m => m.Id == match.Id);
            Assert.Equal(MatchStatus.Accepted, storedMatch.Status);
            Assert.Equal(conversationId, storedMatch.ResultingConversationId);
        }

        var after = await alice.GetFromJsonAsync<TodayConnectionResponse>("/api/matches/today");
        Assert.Equal(MatchStatus.Accepted, after!.Match!.Status);
        Assert.Equal(conversationId, after.Match.ResultingConversationId);

        // 7. Unlocked conversation is usable for letters by both participants
        var letterResponse = await alice.PostAsJsonAsync($"/api/conversations/{conversationId}/messages", new SendMessageRequest("Hello from an accepted match."));
        Assert.Equal(HttpStatusCode.Created, letterResponse.StatusCode);
    }

    [Fact]
    public async Task SimultaneousParallelAcceptsCreateExactlyOneConversation()
    {
        var match = await SeedMatchAsync(_alice, _bob);
        using var alice1 = await ClientAsync(_alice);
        using var alice2 = await ClientAsync(_alice);
        using var bob1 = await ClientAsync(_bob);
        using var bob2 = await ClientAsync(_bob);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<RespondMatchResponse> SendAsync(HttpClient client)
        {
            await gate.Task;
            var res = await client.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(true));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return (await res.Content.ReadFromJsonAsync<RespondMatchResponse>())!;
        }

        var tasks = new[] { SendAsync(alice1), SendAsync(alice2), SendAsync(bob1), SendAsync(bob2) };
        gate.SetResult();
        var results = await Task.WhenAll(tasks);

        var mutuals = results.Where(r => r.State == MatchResponseState.Mutual).ToArray();
        var pendings = results.Where(r => r.State == MatchResponseState.Pending).ToArray();
        Assert.NotEmpty(mutuals);
        Assert.All(pendings, r => Assert.Null(r.ConversationId));
        var conversationIds = mutuals.Select(r => r.ConversationId).Distinct().ToArray();
        var conversationId = Assert.Single(conversationIds);
        Assert.NotNull(conversationId);

        await using var db = postgres.CreateContext();
        Assert.Equal(1, await db.Conversations.CountAsync());
        var stored = await db.Matches.AsNoTracking().SingleAsync(m => m.Id == match.Id);
        Assert.Equal(MatchStatus.Accepted, stored.Status);
        Assert.True(stored.UserAAccepted && stored.UserBAccepted);
        Assert.Equal(conversationId, stored.ResultingConversationId);
    }

    [Fact]
    public async Task SimultaneousSecondAcceptRetriesCreateExactlyOneConversation()
    {
        var match = await SeedMatchAsync(_alice, _bob);
        using var alice = await ClientAsync(_alice);
        using var bob = await ClientAsync(_bob);

        var first = await (await alice.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(true)))
            .Content.ReadFromJsonAsync<RespondMatchResponse>();
        Assert.Equal(MatchResponseState.Pending, first!.State);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<RespondMatchResponse> SendBobAsync()
        {
            await gate.Task;
            var res = await bob.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(true));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return (await res.Content.ReadFromJsonAsync<RespondMatchResponse>())!;
        }

        var tasks = Enumerable.Range(0, 4).Select(_ => SendBobAsync()).ToArray();
        gate.SetResult();
        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.Equal(MatchResponseState.Mutual, r.State));
        var conversationId = Assert.Single(results.Select(r => r.ConversationId).Distinct());
        Assert.NotNull(conversationId);

        await using var db = postgres.CreateContext();
        Assert.Equal(1, await db.Conversations.CountAsync());
    }

    [Fact]
    public async Task RejectionIsTerminalForTheCycleAndIdempotentOnRetry()
    {
        var match = await SeedMatchAsync(_alice, _bob);
        using var alice = await ClientAsync(_alice);
        using var bob = await ClientAsync(_bob);

        // Alice accepts first (Pending), then Bob declines -> terminal Rejected
        var first = await (await alice.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(true)))
            .Content.ReadFromJsonAsync<RespondMatchResponse>();
        Assert.Equal(MatchResponseState.Pending, first!.State);

        var declined = await (await bob.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(false)))
            .Content.ReadFromJsonAsync<RespondMatchResponse>();
        Assert.Equal(MatchResponseState.Rejected, declined!.State);
        Assert.Null(declined.ConversationId);

        // Repeated decline is idempotent
        var declinedAgain = await (await bob.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(false)))
            .Content.ReadFromJsonAsync<RespondMatchResponse>();
        Assert.Equal(MatchResponseState.Rejected, declinedAgain!.State);
        Assert.Null(declinedAgain.ConversationId);

        // Neither user can subsequently accept the rejected match
        Assert.Equal(HttpStatusCode.Conflict, (await alice.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(true))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await bob.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(true))).StatusCode);

        await using var db = postgres.CreateContext();
        Assert.Equal(0, await db.Conversations.CountAsync());
        Assert.Equal(MatchStatus.Rejected, (await db.Matches.AsNoTracking().SingleAsync(m => m.Id == match.Id)).Status);
    }

    [Fact]
    public async Task SimultaneousAcceptAndRejectNeverCreatesConversation()
    {
        var match = await SeedMatchAsync(_alice, _bob);
        using var alice = await ClientAsync(_alice);
        using var bob = await ClientAsync(_bob);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<HttpResponseMessage> SendAsync(HttpClient client, bool accept)
        {
            await gate.Task;
            return await client.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(accept));
        }

        var acceptTask = SendAsync(alice, true);
        var rejectTask = SendAsync(bob, false);
        gate.SetResult();
        var acceptHttp = await acceptTask;
        var rejectHttp = await rejectTask;

        Assert.Equal(HttpStatusCode.OK, rejectHttp.StatusCode);
        Assert.Contains(acceptHttp.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Conflict });
        if (acceptHttp.StatusCode == HttpStatusCode.OK)
        {
            var body = await acceptHttp.Content.ReadFromJsonAsync<RespondMatchResponse>();
            Assert.Equal(MatchResponseState.Pending, body!.State);
            Assert.Null(body.ConversationId);
        }

        Assert.Equal(HttpStatusCode.Conflict, (await alice.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(true))).StatusCode);
        await using var db = postgres.CreateContext();
        Assert.Equal(0, await db.Conversations.CountAsync());
        Assert.Equal(MatchStatus.Rejected, (await db.Matches.AsNoTracking().SingleAsync(m => m.Id == match.Id)).Status);
    }

    [Fact]
    public async Task ExpiredCycleAndExpiredStatusCannotBeAcceptedOrRejected()
    {
        var yesterdayMatch = await SeedMatchAsync(_alice, _bob, cycleDate: Today.AddDays(-1));
        var expiredStatusMatch = await SeedMatchAsync(_alice, _charlie, cycleDate: Today, status: MatchStatus.Expired);
        var activeMatch = await SeedMatchAsync(_bob, _charlie, cycleDate: Today);
        using var alice = await ClientAsync(_alice);
        using var bob = await ClientAsync(_bob);

        Assert.Equal(HttpStatusCode.Conflict, (await alice.PostAsJsonAsync($"/api/matches/{yesterdayMatch.Id}/respond", new RespondMatchRequest(true))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await alice.PostAsJsonAsync($"/api/matches/{yesterdayMatch.Id}/respond", new RespondMatchRequest(false))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await alice.PostAsJsonAsync($"/api/matches/{expiredStatusMatch.Id}/respond", new RespondMatchRequest(true))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await alice.PostAsJsonAsync($"/api/matches/{expiredStatusMatch.Id}/respond", new RespondMatchRequest(false))).StatusCode);

        // Bob accepts today, then clock crosses midnight -> Charlie cannot accept after cycle ends
        var pending = await (await bob.PostAsJsonAsync($"/api/matches/{activeMatch.Id}/respond", new RespondMatchRequest(true)))
            .Content.ReadFromJsonAsync<RespondMatchResponse>();
        Assert.Equal(MatchResponseState.Pending, pending!.State);

        _factory.Clock.Advance(TimeSpan.FromDays(1));
        using var scope = _factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IMatchService>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RespondToMatchAsync(_charlie.Id, activeMatch.Id, true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RespondToMatchAsync(_charlie.Id, activeMatch.Id, false));

        await using var db = postgres.CreateContext();
        Assert.Equal(0, await db.Conversations.CountAsync());
    }

    [Fact]
    public async Task InaccessibleBlockedSoftHiddenCrossCampusAndIneligibleResponsesAreDenied()
    {
        var match = await SeedMatchAsync(_alice, _bob);
        var yesterdayMatch = await SeedMatchAsync(_alice, _bob, cycleDate: Today.AddDays(-1));
        var incubatingMatch = await SeedMatchAsync(_alice, _incubating);
        using var alice = await ClientAsync(_alice);
        using var bob = await ClientAsync(_bob);
        using var charlie = await ClientAsync(_charlie);
        using var foreign = await ClientAsync(_foreign);
        using var incubating = await ClientAsync(_incubating);

        // Outsider, foreign campus, and unknown match IDs receive 403 without leaking match state
        Assert.Equal(HttpStatusCode.Forbidden, (await charlie.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(true))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await charlie.PostAsJsonAsync($"/api/matches/{yesterdayMatch.Id}/respond", new RespondMatchRequest(true))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await foreign.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(true))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.PostAsJsonAsync($"/api/matches/{Guid.NewGuid()}/respond", new RespondMatchRequest(true))).StatusCode);

        // In-incubation participant cannot accept or be accepted
        Assert.Equal(HttpStatusCode.Forbidden, (await incubating.PostAsJsonAsync($"/api/matches/{incubatingMatch.Id}/respond", new RespondMatchRequest(true))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.PostAsJsonAsync($"/api/matches/{incubatingMatch.Id}/respond", new RespondMatchRequest(true))).StatusCode);

        // Soft-hidden participant (pending moderation report) blocks match acceptance in both directions
        await using (var db = postgres.CreateContext())
            await db.Users.Where(u => u.Id == _bob.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsSoftHiddenFromMatchmaking, true));
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(true))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(true))).StatusCode);

        await using (var db = postgres.CreateContext())
            await db.Users.Where(u => u.Id == _bob.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsSoftHiddenFromMatchmaking, false));

        // Symmetric block prevents acceptance in both directions
        await using (var db = postgres.CreateContext())
        {
            db.Blocks.Add(new Block { BlockerId = _alice.Id, BlockedUserId = _bob.Id });
            await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(true))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(true))).StatusCode);

        await using (var db = postgres.CreateContext())
        {
            await db.Blocks.ExecuteDeleteAsync();
            await db.Users.Where(u => u.Id == _bob.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.CampusId, _otherCampus.Id));
        }

        // Cross-campus moved peer cannot be accepted
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(true))).StatusCode);

        // Restore Bob's campus, then verify suspended and deletion-requested accounts fail closed
        await using (var db = postgres.CreateContext())
        {
            await db.Users.Where(u => u.Id == _bob.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.CampusId, _campus.Id));
            await db.Users.Where(u => u.Id == _alice.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Status, AccountStatus.Suspended));
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await alice.PostAsJsonAsync($"/api/matches/{match.Id}/respond", new RespondMatchRequest(true))).StatusCode);
        using (var scope = _factory.Services.CreateScope())
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => scope.ServiceProvider.GetRequiredService<IMatchService>()
                .RespondToMatchAsync(_alice.Id, match.Id, true));

        await using (var db = postgres.CreateContext())
            await db.Users.Where(u => u.Id == _alice.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Status, AccountStatus.DeletionRequested));
        using (var scope = _factory.Services.CreateScope())
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => scope.ServiceProvider.GetRequiredService<IMatchService>()
                .RespondToMatchAsync(_alice.Id, match.Id, true));

        await using (var db = postgres.CreateContext())
            Assert.Equal(0, await db.Conversations.CountAsync());
    }

    [Fact]
    public async Task DatabaseUniqueIndexesEnforceOneConversationPerMatch()
    {
        var matchA = await SeedMatchAsync(_alice, _bob);
        var matchB = await SeedMatchAsync(_alice, _charlie);

        await using (var db = postgres.CreateContext())
        {
            var trackedMatchA = await db.Matches.SingleAsync(m => m.Id == matchA.Id);
            var conv1 = new Conversation { SourceMatchId = matchA.Id, UserAId = _alice.Id, UserBId = _bob.Id, CreatedAt = Now, LastMessageAt = Now };
            db.Conversations.Add(conv1);
            trackedMatchA.ResultingConversationId = conv1.Id;
            await db.SaveChangesAsync();

            // Fresh DbContext simulates an independent concurrent writer hitting IX_Conversations_SourceMatchId
            await using var db2 = postgres.CreateContext();
            db2.Conversations.Add(new Conversation { SourceMatchId = matchA.Id, UserAId = _alice.Id, UserBId = _bob.Id, CreatedAt = Now, LastMessageAt = Now });
            var dupConv = await Assert.ThrowsAsync<DbUpdateException>(() => db2.SaveChangesAsync());
            Assert.Equal("23505", Assert.IsType<PostgresException>(dupConv.InnerException).SqlState);

            // Second match pointing to the same conversation violates IX_Matches_ResultingConversationId
            await using var db3 = postgres.CreateContext();
            var trackedMatchB = await db3.Matches.SingleAsync(m => m.Id == matchB.Id);
            trackedMatchB.ResultingConversationId = conv1.Id;
            var dupMatch = await Assert.ThrowsAsync<DbUpdateException>(() => db3.SaveChangesAsync());
            Assert.Equal("23505", Assert.IsType<PostgresException>(dupMatch.InnerException).SqlState);
        }
    }

    [Fact]
    public async Task UpgradeFromStep14BackfillsSourceMatchIdSanitizesDanglingAndDuplicateLinksAndPassesReadiness()
    {
        var isolated = new IsolatedPostgresDatabase(Environment.GetEnvironmentVariable("VOUCH_TEST_POSTGRES_ADMIN")!);
        await isolated.CreateAsync();
        try
        {
            await using var db = new ApplicationDbContext(
                new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(isolated.ConnectionString).Options,
                PostgresFixture.Encryption, PostgresFixture.Lookup);

            // Migrate only up to Step 14 (DurableAccountDeletion)
            await db.GetService<IMigrator>().MigrateAsync("20261021175206_DurableAccountDeletion");
            await PreviousSchemaData.CopyAsync(postgres, db, "Campuses", "Users", "ProtectionStates");

            var validConvId = Guid.NewGuid();
            var earliestMatchId = Guid.NewGuid();
            var duplicateMatchId = Guid.NewGuid();
            var danglingMatchId = Guid.NewGuid();
            await db.Database.OpenConnectionAsync();
            var conn = (NpgsqlConnection)db.Database.GetDbConnection();
            await using (var cmd = new NpgsqlCommand("""
                INSERT INTO "Conversations" ("Id", "UserAId", "UserBId", "Status", "AdaptiveRevealThreshold", "QualifyingMessageCount", "CurrentClarityStage", "LastMessageAt", "CreatedAt")
                VALUES (@convId, @alice, @bob, 1, 40, 0, 0, @now, @now);
                INSERT INTO "Matches" ("Id", "CampusId", "UserAId", "UserBId", "CycleDate", "CompatibilityScore", "SharedDeepValuesCount", "SharedInterestsCount", "TrustScoreDifferential", "Status", "UserAAccepted", "UserBAccepted", "ResultingConversationId", "CreatedAt")
                VALUES
                    (@earliest, @campus, @alice, @bob, @today, 0.85, 2, 2, 0, 2, true, true, @convId, @earlier),
                    (@dup, @campus, @alice, @bob, @today, 0.85, 2, 2, 0, 2, true, true, @convId, @later),
                    (@dangling, @campus, @alice, @charlie, @today, 0.80, 1, 1, 0, 2, true, true, @missingConv, @now);
                """, conn))
            {
                cmd.Parameters.AddWithValue("convId", validConvId);
                cmd.Parameters.AddWithValue("alice", _alice.Id);
                cmd.Parameters.AddWithValue("bob", _bob.Id);
                cmd.Parameters.AddWithValue("charlie", _charlie.Id);
                cmd.Parameters.AddWithValue("campus", _campus.Id);
                cmd.Parameters.AddWithValue("earliest", earliestMatchId);
                cmd.Parameters.AddWithValue("dup", duplicateMatchId);
                cmd.Parameters.AddWithValue("dangling", danglingMatchId);
                cmd.Parameters.AddWithValue("missingConv", Guid.NewGuid());
                cmd.Parameters.AddWithValue("today", Today);
                cmd.Parameters.AddWithValue("now", Now);
                cmd.Parameters.AddWithValue("earlier", Now.AddMinutes(-10));
                cmd.Parameters.AddWithValue("later", Now.AddMinutes(-5));
                await cmd.ExecuteNonQueryAsync();
            }

            // Apply Step 15 upgrade via DatabaseUpgrade
            var report = await new DatabaseUpgrade(db, PostgresFixture.Encryption, PostgresFixture.Lookup).ApplyAsync(backupConfirmed: true);
            Assert.True(report.CanApply);

            // Schema baseline and readiness checks must pass without drift
            Assert.NotEmpty(await new LegacySchemaBaseline(db).IdentifyAsync());
            await DatabaseReadinessCheck.VerifyAsync(db, PostgresFixture.Lookup, PostgresFixture.Encryption);

            var conv = await db.Conversations.AsNoTracking().SingleAsync(c => c.Id == validConvId);
            Assert.Equal(earliestMatchId, conv.SourceMatchId);
            Assert.Equal(validConvId, (await db.Matches.AsNoTracking().SingleAsync(m => m.Id == earliestMatchId)).ResultingConversationId);
            Assert.Null((await db.Matches.AsNoTracking().SingleAsync(m => m.Id == duplicateMatchId)).ResultingConversationId);
            Assert.Null((await db.Matches.AsNoTracking().SingleAsync(m => m.Id == danglingMatchId)).ResultingConversationId);

            // Idempotent SQL script from Step 14 -> current runs cleanly when re-applied
            var script = db.GetService<IMigrator>().GenerateScript("20261021175206_DurableAccountDeletion", options: MigrationsSqlGenerationOptions.Idempotent);
            await db.Database.ExecuteSqlRawAsync(script);
        }
        finally
        {
            await isolated.DisposeAsync();
        }
    }
}
