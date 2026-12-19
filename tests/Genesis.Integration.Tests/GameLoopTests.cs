using Genesis.Contracts;
using Genesis.Server;
using Genesis.Simulation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Genesis.Integration.Tests;

public sealed class GameLoopTests
{
    private readonly ContentPack pack = ContentPack.Load(Path.Combine(AppContext.BaseDirectory, "Content"));
    private readonly DateTimeOffset now = DateTimeOffset.UnixEpoch;

    [Fact]
    public void RejectedReplacementKeepsExistingMatchesAndUnclaimedTickets()
    {
        using var loop = new GameLoop(new ConfigurationBuilder().Build(), new NoCompiler(), NullLogger<GameLoop>.Instance);
        var tickets = Enumerable.Range(1, 8)
            .Select(seed => loop.Issue(new JoinRequest { seed = seed }, pack, null, now)).ToArray();

        Assert.Throws<InvalidOperationException>(() => loop.Issue(new(), pack, null, now.AddMinutes(1)));
        var later = now.AddMinutes(3);
        Assert.Throws<InvalidOperationException>(() => loop.Issue(new() { preset = "unknown" }, pack, null, later));
        Assert.Throws<InvalidOperationException>(() => loop.Issue(new(), pack, [], later));
        foreach (var ticket in tickets)
        {
            var resumed = loop.Issue(new() { resumeToken = ticket.resumeToken }, pack, null, later);
            Assert.Equal(ticket.matchId, resumed.matchId);
        }
        var replacement = loop.Issue(new(), pack, null, later.AddMinutes(2));
        Assert.DoesNotContain(tickets, ticket => ticket.matchId == replacement.matchId);
    }

    [Fact]
    public void FullSpectatorListReusesExpiredSlotsWithoutEvictingRenewedTickets()
    {
        using var loop = new GameLoop(new ConfigurationBuilder().Build(), new NoCompiler(), NullLogger<GameLoop>.Instance);
        var match = loop.Issue(new(), pack, null, now);
        var spectator = new JoinRequest { spectator = true, matchId = match.matchId };
        var tickets = Enumerable.Range(1, 8).Select(_ => loop.Issue(spectator, pack, null, now)).ToArray();
        Assert.Throws<InvalidOperationException>(() => loop.Issue(spectator, pack, null, now));

        var resume = new JoinRequest { resumeToken = tickets[0].resumeToken };
        loop.Issue(resume, pack, null, now.AddMinutes(1));
        var later = now.AddMinutes(2);
        for (int i = 0; i < 7; i++)
            Assert.Equal(match.matchId, loop.Issue(spectator, pack, null, later).matchId);
        Assert.Equal(tickets[0].sessionId, loop.Issue(resume, pack, null, later).sessionId);
        Assert.Throws<InvalidOperationException>(() => loop.Issue(spectator, pack, null, later));
    }
}
