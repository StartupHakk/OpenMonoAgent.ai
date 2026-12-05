namespace OpenMono.Acp;

public sealed class AcpServerSettings
{











    public bool Enabled { get; set; } = false;
    public int Port { get; set; } = 7475;
    /// <summary>
    /// Ignored. The ACP server always binds loopback; a stored <c>true</c> cannot
    /// widen the listen address. The property remains so older settings files deserialize.
    /// </summary>
    public bool BindAllInterfaces { get; set; } = false;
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
