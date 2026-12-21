using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using QaaS.Framework.Configurations.CustomValidationAttributes;

namespace QaaS.Framework.Protocols.ConfigurationObjects.Packet;

/// <summary>
/// Shared SSH and tool configuration for a packet bench.
/// </summary>
/// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
public abstract record PacketBenchConfig
{
    /// <summary>SSH hostname or address of the remote packet bench.</summary>
    [Required, Description("SSH hostname or address of the remote packet bench")]
    public string Host { get; init; } = string.Empty;

    /// <summary>Trusted SSH server public key fingerprint from the bench administrator.</summary>
    [Required, RegularExpression(@"^SHA256:[A-Za-z0-9+/]{43}$"),
     Description("SSH host key fingerprint, in OpenSSH SHA256 format without padding")]
    public string HostKeySha256 { get; init; } = string.Empty;

    /// <summary>SSH port of the remote packet bench.</summary>
    [Range(1, 65535), DefaultValue(22), Description("SSH port of the remote packet bench")]
    public int Port { get; init; } = 22;

    /// <summary>SSH username used to access the remote packet bench.</summary>
    [Required, Description("SSH username used to access the remote packet bench")]
    public string Username { get; init; } = string.Empty;

    /// <summary>SSH password used to access the remote packet bench.</summary>
    [RequiredIfAny(nameof(PrivateKeyPath), [null])]
    [Description("SSH password. Use Password or PrivateKeyPath")]
    public string? Password { get; init => field = string.IsNullOrWhiteSpace(value) ? null : value; }

    /// <summary>Local path to the SSH private key used to access the remote packet bench.</summary>
    [Description("Local path to the SSH private key. Use PrivateKeyPath or Password")]
    public string? PrivateKeyPath { get; init => field = string.IsNullOrWhiteSpace(value) ? null : value; }

    /// <summary>Passphrase for the SSH private key.</summary>
    [NullIfAny(nameof(PrivateKeyPath), [null])]
    [Description("Passphrase for the SSH private key")]
    public string? PrivateKeyPassphrase { get; init => field = string.IsNullOrWhiteSpace(value) ? null : value; }

    /// <summary>Operating system and shell used by the remote bench.</summary>
    [EnumDataType(typeof(PacketOperatingSystem)), DefaultValue(PacketOperatingSystem.Linux), Description("Operating system and shell used by the remote bench")]
    public PacketOperatingSystem OperatingSystem { get; init; } = PacketOperatingSystem.Linux;

    // A single Runner variable can supply both tools. Only the active tool needs a path.
    [JsonIgnore]
    internal string? ReplayNic => (this as PacketSenderConfig)?.TransmitInterface;
    [JsonIgnore]
    internal string? CaptureNic => (this as PacketReaderConfig)?.CaptureInterface;

    /// <summary>Remote directory used for temporary replay files.</summary>
    [RequiredOrNullBasedOnOtherFieldsConfiguration([nameof(ReplayNic)], true)]
    [DefaultValue("/tmp/qaas"), Description("Directory for temporary replay data. Use an absolute Windows path on Windows")]
    public string RemoteTempDirectory { get; init; } = "/tmp/qaas";

    /// <summary>Path or command name of dumpcap on the remote bench.</summary>
    [RequiredOrNullBasedOnOtherFieldsConfiguration([nameof(CaptureNic)], true)]
    [DefaultValue("dumpcap"), Description("Path or command name of dumpcap on the remote bench")]
    public string DumpcapPath { get; init; } = "dumpcap";

    /// <summary>Path or command name of tcpreplay on the remote bench.</summary>
    [RequiredOrNullBasedOnOtherFieldsConfiguration([nameof(ReplayNic)], true)]
    [DefaultValue("tcpreplay"), Description("Path or command name of tcpreplay on the remote bench")]
    public string TcpreplayPath { get; init; } = "tcpreplay";

    /// <summary>Maximum number of seconds for connection setup, tool startup and command overhead.</summary>
    [Range(1, 300), DefaultValue(30), Description("Timeout in seconds for connection setup, tool startup and command overhead")]
    public int CommandTimeoutSeconds { get; init; } = 30;
}
