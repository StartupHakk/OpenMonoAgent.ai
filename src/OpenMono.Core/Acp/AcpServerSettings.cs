namespace OpenMono.Acp;

public sealed class AcpServerSettings
{











    public bool Enabled { get; set; } = false;
    public int Port { get; set; } = 7475;
    public bool BindAllInterfaces { get; set; } = false;

    /// <summary>Per-install bearer required on every <c>/api/v1</c> request.
    /// Empty rejects every request (fail closed).</summary>
    public string AuthToken { get; set; } = "";

    /// <summary>Browser <c>Origin</c> values allowed to call the API. A missing
    /// Origin (the host bridge, curl, the extension host) is allowed. Any other
    /// Origin is rejected.</summary>
    public string[] AllowedOrigins { get; set; } = [];
    public int SessionTtlHours { get; set; } = 0;
    public int PendingUserResponseTimeoutMinutes { get; set; } = 10;







    public string SessionsDirectory { get; set; } = "/data/acp-sessions";

    public TimeSpan PendingUserResponseTimeout => TimeSpan.FromMinutes(PendingUserResponseTimeoutMinutes);
}







public sealed class PendingUserResponseException : Exception
{
    public string PauseId { get; }
    public PendingResponseKind Kind { get; }

    public PendingUserResponseException(string id, PendingResponseKind kind)
        : base($"Awaiting client {kind} response for pause id {id}")
    {
        PauseId = id;
        Kind = kind;
    }
}

public enum PendingResponseKind { Permission, UserInput, ToggleMode, PlaybookApproval, Secret }
