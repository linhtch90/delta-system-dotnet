using System.Net;

namespace Delta.Common.Domain;

public class DeltaBusinessException : Exception
{
    public DeltaBusinessException(HttpStatusCode statusCode, string errorCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        if (string.IsNullOrWhiteSpace(errorCode))
        {
            throw new ArgumentException("An error code is required.", nameof(errorCode));
        }

        StatusCode = statusCode;
        ErrorCode = errorCode;
    }

    public HttpStatusCode StatusCode { get; }

    public string ErrorCode { get; }
}

public sealed class DownstreamProblemException : Exception
{
    public DownstreamProblemException(int statusCode, string title, string detail, string? errorCode = null, Exception? innerException = null)
        : base(detail, innerException)
    {
        StatusCode = statusCode;
        Title = string.IsNullOrWhiteSpace(title) ? "DOWNSTREAM_ERROR" : title;
        Detail = detail;
        ErrorCode = errorCode;
    }

    public int StatusCode { get; }

    public string Title { get; }

    public string Detail { get; }

    public string? ErrorCode { get; }
}
