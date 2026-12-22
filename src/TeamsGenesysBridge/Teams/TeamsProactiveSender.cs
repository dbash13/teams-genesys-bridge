using Microsoft.Teams.Apps;

namespace TeamsGenesysBridge.Teams;

public sealed class TeamsProactiveSender(TeamsBotApplication teamsApp) : ITeamsProactiveSender
{
    public async Task SendTextAsync(
        string conversationId,
        Uri serviceUrl,
        string text,
        CancellationToken cancellationToken)
    {
        await teamsApp.SendAsync(
            conversationId,
            text,
            serviceUrl,
            cancellationToken: cancellationToken);
    }
}
