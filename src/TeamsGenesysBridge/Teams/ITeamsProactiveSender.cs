namespace TeamsGenesysBridge.Teams;

public interface ITeamsProactiveSender
{
    Task SendTextAsync(
        string conversationId,
        Uri serviceUrl,
        string text,
        CancellationToken cancellationToken);
}
