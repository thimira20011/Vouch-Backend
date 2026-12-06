using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Vouch.Application.Common;
using Vouch.Application.Features.Matching;
using Vouch.Domain.Entities;
using Vouch.Domain.Enums;
using Vouch.Domain.Services;
using Vouch.Infrastructure.Persistence;
using Vouch.Infrastructure.Security;

namespace Vouch.Infrastructure.Services;

public class MatchService : IMatchService
{
    private readonly ApplicationDbContext _context;
    private readonly ILogger<MatchService> _logger;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _clock;
    private readonly CampusBoundary? _boundary;

    public MatchService(
        ApplicationDbContext context,
        ILogger<MatchService> logger,
        IMemoryCache cache,
        TimeProvider? clock = null,
        CampusBoundary? boundary = null)
    {
        _context = context;
        _logger = logger;
        _cache = cache;
        _clock = clock ?? TimeProvider.System;
        _boundary = boundary;
    }

    public async Task<TodayConnectionResponse> GetTodayConnectionAsync(Guid userId, CancellationToken ct = default)
    {
        await MemberEligibility.RequireActiveAsync(_context, userId, ct);
        var now = _clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var cacheKey = CacheKey(userId, today);

        if (_cache.TryGetValue(cacheKey, out TodayConnectionResponse? cached) && cached is not null)
        {
            if (cached.Match is null || await ResourceAccess.CanPeerAsync(_context, userId, cached.Match.MatchedUserId, ct) &&
                await _context.Users.CountAsync(u => (u.Id == userId || u.Id == cached.Match.MatchedUserId) && !u.IsSoftHiddenFromMatchmaking, ct) == 2 &&
                await _context.Matches.AnyAsync(m => m.Id == cached.Match.MatchId && m.CycleDate == today &&
                    (m.UserAId == userId && m.UserBId == cached.Match.MatchedUserId || m.UserBId == userId && m.UserAId == cached.Match.MatchedUserId) &&
                    m.UserA.CampusId == m.CampusId && m.UserB.CampusId == m.CampusId, ct))
            {
                if (cached.Match is null) return cached;
                var currentPhoto = await _context.Users.Where(u => u.Id == cached.Match.MatchedUserId).Select(u => u.OriginalPhotoUrl).SingleAsync(ct);
                return cached with { Match = cached.Match with { AbstractPhotoUrl = PhotoUrls.ForStage(currentPhoto, cached.Match.MatchedUserId, RevealClarityStage.Abstract0) } };
            }
            _cache.Remove(cacheKey);
        }

        var user = await _context.Users
            .AsNoTracking()
            .Include(u => u.Campus)
            .FirstOrDefaultAsync(u => u.Id == userId, ct)
            ?? throw new KeyNotFoundException("User not found.");

        // 1. Check if user already has a match for today
        var existingMatch = await _context.Matches
            .AsNoTracking()
            .Include(m => m.UserA)
            .Include(m => m.UserB)
            .FirstOrDefaultAsync(m => (m.UserAId == userId || m.UserBId == userId) && m.CycleDate == today &&
                m.UserA.CampusId == m.CampusId && m.UserB.CampusId == m.CampusId &&
                m.UserA.Status == AccountStatus.Active && m.UserB.Status == AccountStatus.Active &&
                m.UserA.EmailVerifiedAt != null && m.UserA.OnboardingCompletedAt != null && m.UserB.EmailVerifiedAt != null && m.UserB.OnboardingCompletedAt != null &&
                !m.UserA.IsSoftHiddenFromMatchmaking && !m.UserB.IsSoftHiddenFromMatchmaking &&
                !_context.Blocks.Any(b => b.BlockerId == m.UserAId && b.BlockedUserId == m.UserBId || b.BlockerId == m.UserBId && b.BlockedUserId == m.UserAId), ct);

        if (existingMatch != null)
        {
            var matchedUser = existingMatch.UserAId == userId ? existingMatch.UserB : existingMatch.UserA;
            MemberEligibility.RequireActive(matchedUser);
            var sharedValues = user.DeepValues.Intersect(matchedUser.DeepValues, StringComparer.OrdinalIgnoreCase).ToList();
            var sharedInterests = user.IntellectualInterests.Intersect(matchedUser.IntellectualInterests).ToList();

            var matchDto = new DailyMatchDto(
                MatchId: existingMatch.Id,
                MatchedUserId: matchedUser.Id,
                MatchedUserFullName: matchedUser.FullName,
                Faculty: matchedUser.Faculty,
                Department: matchedUser.Department,
                Bio: matchedUser.Bio,
                TrustScore: matchedUser.TrustScore,
                HasFoundingMemberBadge: matchedUser.HasFoundingMemberBadge,
                SharedDeepValues: sharedValues,
                SharedInterests: sharedInterests,
                CompatibilityScore: existingMatch.CompatibilityScore,
                Status: existingMatch.Status,
                AbstractPhotoUrl: PhotoUrls.ForStage(matchedUser.OriginalPhotoUrl, matchedUser.Id, RevealClarityStage.Abstract0),
                ResultingConversationId: existingMatch.ResultingConversationId
            );

            var matchResult = new TodayConnectionResponse(HasMatch: true, Match: matchDto, Reflection: null);
            CacheUntilCycleEnd(cacheKey, matchResult, now);
            return matchResult;
        }

        // 2. If no match exists today, fetch Daily Reflection (REQ-12)
        var primaryInterest = user.IntellectualInterests.FirstOrDefault();
        var reflection = await _context.Reflections
            .AsNoTracking()
            .Where(r => r.Category == primaryInterest)
            .OrderBy(r => Guid.NewGuid())
            .FirstOrDefaultAsync(ct)
            ?? await _context.Reflections.AsNoTracking().OrderBy(r => Guid.NewGuid()).FirstOrDefaultAsync(ct);

        var reflectionDto = reflection != null
            ? new DailyReflectionDto(
                Quote: reflection.Quote,
                Author: reflection.Author,
                ThoughtProvokingQuestion: reflection.ThoughtProvokingQuestion,
                InterestCategory: reflection.Category.ToString())
            : new DailyReflectionDto(
                Quote: "The soul becomes dyed with the color of its thoughts.",
                Author: "Marcus Aurelius",
                ThoughtProvokingQuestion: "What contemplation brought you peace today?",
                InterestCategory: "Philosophy");

        var result = new TodayConnectionResponse(HasMatch: false, Match: null, Reflection: reflectionDto);
        CacheUntilCycleEnd(cacheKey, result, now);
        return result;
    }

    public async Task<RespondMatchResponse> RespondToMatchAsync(Guid userId, Guid matchId, bool accept, CancellationToken ct = default)
    {
        var campusId = await _context.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => (Guid?)u.CampusId)
            .SingleOrDefaultAsync(ct)
            ?? throw new EligibilityException("Account is unavailable.");

        if (_boundary is not null) await _boundary.RequireAsync(_context, campusId, ct);

        await using var transaction = await _context.Database.BeginTransactionAsync(ct);
        // Consistent lock hierarchy (Campuses -> Matches) prevents deadlocks with other campus-locked mutations.
        await _context.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM \"Campuses\" WHERE \"Id\" = {campusId} FOR UPDATE", ct);

        var caller = await _context.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId, ct)
            ?? throw new EligibilityException("Account is unavailable.");
        if (caller.CampusId != campusId)
            throw new EligibilityException("Account campus changed; retry the request.");
        SessionService.EnsureUsable(caller);
        MemberEligibility.RequireActive(caller);
        if (caller.IsSoftHiddenFromMatchmaking)
            throw new EligibilityException("Match is unavailable.");

        // Verify caller participation and campus before locking the match row so outsiders cannot probe foreign IDs.
        var isParticipant = await _context.Matches.AsNoTracking()
            .AnyAsync(m => m.Id == matchId && m.CampusId == campusId && (m.UserAId == userId || m.UserBId == userId), ct);
        if (!isParticipant)
            throw new EligibilityException("Match is unavailable.");

        await _context.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM \"Matches\" WHERE \"Id\" = {matchId} FOR UPDATE", ct);

        var match = await _context.Matches.SingleOrDefaultAsync(m => m.Id == matchId, ct)
            ?? throw new EligibilityException("Match is unavailable.");
        await _context.Entry(match).ReloadAsync(ct);

        if (match.CampusId != campusId || (match.UserAId != userId && match.UserBId != userId))
            throw new EligibilityException("Match is unavailable.");

        var peerId = match.UserAId == userId ? match.UserBId : match.UserAId;
        var peer = await ResourceAccess.RequirePeerAsync(_context, userId, peerId, ct: ct);
        if (peer.CampusId != match.CampusId || peer.IsSoftHiddenFromMatchmaking)
            throw new EligibilityException("Match is unavailable.");

        var now = _clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);

        if (match.Status == MatchStatus.Expired || match.CycleDate != today)
            throw new InvalidOperationException("This match has expired and can no longer be responded to.");

        if (match.Status == MatchStatus.Rejected)
        {
            if (accept)
                throw new InvalidOperationException("This match has been declined for this cycle.");

            await transaction.CommitAsync(ct);
            InvalidateMatchCache(match.UserAId, today);
            InvalidateMatchCache(match.UserBId, today);
            return new RespondMatchResponse(
                MatchId: match.Id,
                State: MatchResponseState.Rejected,
                ConversationId: null,
                Message: "Match declined for this cycle.");
        }

        if (match.Status == MatchStatus.Accepted)
        {
            if (!accept)
                throw new InvalidOperationException("This match has already been mutually accepted.");

            var existingConversationId = await ResolveExistingConversationIdAsync(match, ct)
                ?? throw new InvalidOperationException("This match's conversation is no longer available.");

            if (match.ResultingConversationId != existingConversationId)
            {
                match.ResultingConversationId = existingConversationId;
                match.UpdatedAt = now;
                await _context.SaveChangesAsync(ct);
            }

            await transaction.CommitAsync(ct);
            InvalidateMatchCache(match.UserAId, today);
            InvalidateMatchCache(match.UserBId, today);
            return new RespondMatchResponse(
                MatchId: match.Id,
                State: MatchResponseState.Mutual,
                ConversationId: existingConversationId,
                Message: "Mutual connection established! Letter conversation unlocked.");
        }

        if (!accept)
        {
            match.Status = MatchStatus.Rejected;
            match.UpdatedAt = now;
            await _context.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            _logger.LogInformation("Match rejected. MatchId={MatchId} UserId={UserId}", match.Id, userId);
            InvalidateMatchCache(match.UserAId, today);
            InvalidateMatchCache(match.UserBId, today);

            return new RespondMatchResponse(
                MatchId: match.Id,
                State: MatchResponseState.Rejected,
                ConversationId: null,
                Message: "Match declined for this cycle.");
        }

        var isUserA = match.UserAId == userId;
        var alreadyAcceptedByCaller = isUserA ? match.UserAAccepted : match.UserBAccepted;
        if (isUserA) match.UserAAccepted = true;
        else match.UserBAccepted = true;

        if (match.UserAAccepted && match.UserBAccepted)
        {
            var conversationId = await ResolveExistingConversationIdAsync(match, ct);
            if (conversationId is null)
            {
                var conversation = new Conversation
                {
                    SourceMatchId = match.Id,
                    UserAId = match.UserAId,
                    UserBId = match.UserBId,
                    Status = ConversationStatus.Active,
                    AdaptiveRevealThreshold = SlowBurnCalculator.DefaultThreshold,
                    CreatedAt = now,
                    LastMessageAt = now
                };
                _context.Conversations.Add(conversation);
                conversationId = conversation.Id;
            }

            match.Status = MatchStatus.Accepted;
            match.ResultingConversationId = conversationId;
            match.UpdatedAt = now;
            await _context.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);

            _logger.LogInformation("Match accepted — conversation started. MatchId={MatchId} ConversationId={ConversationId}",
                match.Id, conversationId);
            InvalidateMatchCache(match.UserAId, today);
            InvalidateMatchCache(match.UserBId, today);

            return new RespondMatchResponse(
                MatchId: match.Id,
                State: MatchResponseState.Mutual,
                ConversationId: conversationId,
                Message: "Mutual connection established! Letter conversation unlocked.");
        }

        if (!alreadyAcceptedByCaller)
        {
            match.UpdatedAt = now;
            await _context.SaveChangesAsync(ct);
        }

        await transaction.CommitAsync(ct);
        if (!alreadyAcceptedByCaller)
            _logger.LogInformation("Match acceptance recorded (pending partner). MatchId={MatchId} UserId={UserId}",
                match.Id, userId);

        InvalidateMatchCache(match.UserAId, today);
        InvalidateMatchCache(match.UserBId, today);

        return new RespondMatchResponse(
            MatchId: match.Id,
            State: MatchResponseState.Pending,
            ConversationId: null,
            Message: "Acceptance recorded. Waiting for your match to respond.");
    }

    private async Task<Guid?> ResolveExistingConversationIdAsync(DailyMatch match, CancellationToken ct)
    {
        if (match.ResultingConversationId is { } id &&
            await _context.Conversations.AsNoTracking().AnyAsync(c => c.Id == id, ct))
            return id;

        return await _context.Conversations.AsNoTracking()
            .Where(c => c.SourceMatchId == match.Id)
            .Select(c => (Guid?)c.Id)
            .SingleOrDefaultAsync(ct);
    }

    private static string CacheKey(Guid userId, DateOnly cycleDate) => $"match:{userId}:{cycleDate:yyyy-MM-dd}";

    private void CacheUntilCycleEnd(string cacheKey, TodayConnectionResponse value, DateTimeOffset now)
    {
        var midnight = new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
        var ttl = midnight - now;
        if (ttl > TimeSpan.Zero)
            _cache.Set(cacheKey, value, ttl);
    }

    /// <summary>Step 24: Removes the today-connection cache entry for a specific user.</summary>
    private void InvalidateMatchCache(Guid userId, DateOnly cycleDate)
        => _cache.Remove(CacheKey(userId, cycleDate));

    public async Task GenerateDailyMatchesForCampusAsync(Guid campusId, CancellationToken ct = default)
    {
        if (_boundary is not null) await _boundary.RequireAsync(_context, campusId, ct);
        var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);

        // Active non-hidden users who are not in-incubation and not deletion requested
        var eligibleUsers = await _context.Users
            .Where(u => u.CampusId == campusId &&
                        u.Status == AccountStatus.Active &&
                        u.EmailVerifiedAt != null && u.OnboardingCompletedAt != null &&
                        !u.IsSoftHiddenFromMatchmaking &&
                        u.DeletionRequestedAt == null)
            .ToListAsync(ct);

        // Get blocked pairs
        var blockedPairs = await _context.Blocks.AsNoTracking().Select(b => new { b.BlockerId, b.BlockedUserId }).ToListAsync(ct);
        var blockedSet = new HashSet<(Guid, Guid)>(blockedPairs.Select(b => (b.BlockerId, b.BlockedUserId)));

        // Get already matched today
        var existingMatchesToday = await _context.Matches
            .AsNoTracking()
            .Where(m => m.CampusId == campusId && m.CycleDate == today)
            .Select(m => new { m.UserAId, m.UserBId })
            .ToListAsync(ct);

        var matchedUserIds = new HashSet<Guid>(
            existingMatchesToday.Select(m => m.UserAId).Concat(existingMatchesToday.Select(m => m.UserBId)));

        var candidatePool = eligibleUsers.Where(u => !matchedUserIds.Contains(u.Id)).ToList();
        var paired = new HashSet<Guid>();

        for (int i = 0; i < candidatePool.Count; i++)
        {
            var userA = candidatePool[i];
            if (paired.Contains(userA.Id)) continue;

            MatchScoreResult? bestScore = null;
            User? bestPartner = null;

            for (int j = i + 1; j < candidatePool.Count; j++)
            {
                var userB = candidatePool[j];
                if (paired.Contains(userB.Id)) continue;

                // Check blocks (NFR-13)
                if (blockedSet.Contains((userA.Id, userB.Id)) || blockedSet.Contains((userB.Id, userA.Id)))
                    continue;

                var score = MatchmakingScorer.EvaluateCompatibility(userA, userB);
                if (score.IsQualityMatch && (bestScore == null || score.CompatibilityScore > bestScore.CompatibilityScore))
                {
                    bestScore = score;
                    bestPartner = userB;
                }
            }

            if (bestPartner != null && bestScore != null)
            {
                var match = new DailyMatch
                {
                    CampusId = campusId,
                    UserAId = userA.Id,
                    UserBId = bestPartner.Id,
                    CycleDate = today,
                    CompatibilityScore = bestScore.CompatibilityScore,
                    SharedDeepValuesCount = bestScore.SharedDeepValuesCount,
                    SharedInterestsCount = bestScore.SharedInterestsCount,
                    TrustScoreDifferential = bestScore.TrustScoreDifferential,
                    Status = MatchStatus.Pending
                };

                _context.Matches.Add(match);
                paired.Add(userA.Id);
                paired.Add(bestPartner.Id);
            }
        }

        await _context.SaveChangesAsync(ct);
    }
}
