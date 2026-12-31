namespace Cloudfort.Top;

/// <summary>Base of every error this SDK throws, so one catch covers the client.</summary>
public class TopException : Exception
{
    public TopException(string message)
        : base(message)
    {
    }

    public TopException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>The client or a token was built from inputs Top cannot accept; no request was made.</summary>
public sealed class ConfigException : TopException
{
    public ConfigException(string message)
        : base(message)
    {
    }
}

/// <summary>Top answered with a status outside 2xx. <see cref="Exception.Message"/> is the service's own sentence.</summary>
public sealed class ApiException : TopException
{
    public ApiException(int status, string path, string message, object? body = null)
        : base(message)
    {
        Status = status;
        Path = path;
        Body = body;
    }

    /// <summary>The HTTP status, or 408 for a <see cref="TopClient.WaitForMatchAsync"/> that ran out of time.</summary>
    public int Status { get; }

    /// <summary>The request path, without the base URL or query.</summary>
    public string Path { get; }

    /// <summary>The decoded JSON body, or the raw text when the answer was not JSON.</summary>
    public object? Body { get; }

    /// <summary>Also the answer to a match code you are not part of, so a code is not an oracle.</summary>
    public bool IsNotFound => Status == 404;

    /// <summary>The credential is missing, unknown, expired, or not privileged for this call.</summary>
    public bool IsAuth => Status is 401 or 403;

    /// <summary>Worth retrying: Top or something in front of it failed, not your request.</summary>
    public bool IsTransient => Status >= 500;
}

/// <summary>
/// Something answered 2xx with a body that is not Top's: a captive portal, a proxy page, or a wrong
/// base URL. Whether the call was carried out is unknown.
/// </summary>
public sealed class ResponseException : TopException
{
    public ResponseException(string path, object? body, Exception? inner = null)
        : base("the answer is not a Top response", inner!)
    {
        Path = path;
        Body = body;
    }

    public string Path { get; }

    /// <summary>The decoded JSON body, or the raw text when the answer was not JSON.</summary>
    public object? Body { get; }
}

/// <summary>The request never reached Top, or never came back: DNS, TLS, refused, timed out, cancelled.</summary>
public sealed class NetworkException : TopException
{
    public NetworkException(string path, string message, bool timedOut = false, Exception? inner = null)
        : base(message, inner!)
    {
        Path = path;
        TimedOut = timedOut;
    }

    public string Path { get; }

    public bool TimedOut { get; }
}
