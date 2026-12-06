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
    /// <summary>
    /// Extra host names (exact, case-insensitive, no wildcards) accepted in the
    /// <c>Host</c> header besides loopback. Empty by default. Use it when another
    /// container reaches the server by a container or network alias name. Merged
    /// with <c>OPENMONO_ACP_ALLOWED_HOSTS</c> (comma-separated). Only read from the
    /// user-level settings file, never from a project's <c>.openmono/settings.json</c>.
    /// </summary>
    public List<string> AllowedHosts { get; set; } = [];
    public int PendingUserResponseTimeoutMinutes { get; set; } = 10;







    public string SessionsDirectory { get; set; } = "/data/acp-sessions";

    /// <summary>
    /// Directory for this run's ACP token file. Empty = <c>OPENMONO_ACP_TOKEN_DIR</c> (the
    /// per-container mount set by launchers), else a per-port directory under the XDG state
    /// dir. See <see cref="AcpAuthToken"/>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? TokenDirectory { get; set; }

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
