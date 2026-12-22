using System.Net;
using System.Net.Http.Headers;

namespace TeamsGenesysBridge.Genesys;

public sealed class GenesysAuthHandler(GenesysTokenProvider tokenProvider) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        byte[]? bufferedContent = request.Content is not null
            ? await request.Content.ReadAsByteArrayAsync(cancellationToken)
            : null;

        string token = await tokenProvider.GetAccessTokenAsync(cancellationToken);
        using HttpRequestMessage firstAttempt = GenesysTransientRetryHandler.CloneRequest(request, bufferedContent);
        firstAttempt.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        HttpResponseMessage response = await base.SendAsync(firstAttempt, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return response;
        }

        // Genesys may revoke an OAuth token before its nominal expires_in; evict and retry once.
        response.Dispose();
        await tokenProvider.InvalidateTokenAsync(token, cancellationToken);

        string refreshedToken = await tokenProvider.GetAccessTokenAsync(cancellationToken);
        using HttpRequestMessage retryAttempt = GenesysTransientRetryHandler.CloneRequest(request, bufferedContent);
        retryAttempt.Headers.Authorization = new AuthenticationHeaderValue("Bearer", refreshedToken);

        return await base.SendAsync(retryAttempt, cancellationToken);
    }
}
