using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Delta.Common.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Delta.Observability;

public static class DownstreamHttpResponseExtensions
{
    public static async Task EnsureDeltaSuccessAsync(this HttpResponseMessage response, CancellationToken cancellationToken = default)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        ProblemDetails? problem = null;
        try
        {
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (mediaType is not null && mediaType.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                problem = await response.Content.ReadFromJsonAsync<ProblemDetails>(DeltaJson.Options, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (JsonException)
        {
        }
        catch (NotSupportedException)
        {
        }

        var statusCode = problem?.Status ?? (int)response.StatusCode;
        var title = problem?.Title ?? "DOWNSTREAM_ERROR";
        var detail = problem?.Detail ?? $"Downstream service returned HTTP {(int)response.StatusCode}.";
        string? errorCode = null;
        if (problem?.Extensions.TryGetValue("errorCode", out var extension) == true)
        {
            errorCode = extension?.ToString();
        }

        throw new DownstreamProblemException(statusCode, title, detail, errorCode, CreateException(statusCode));
    }

    private static HttpRequestException? CreateException(int statusCode) => statusCode switch
    {
        _ when statusCode >= 500 => new HttpRequestException($"Downstream returned {statusCode}."),
        _ => null
    };
}
