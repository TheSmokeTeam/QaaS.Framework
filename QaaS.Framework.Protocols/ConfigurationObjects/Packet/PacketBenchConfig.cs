using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace QaaS.Framework.Protocols.ConfigurationObjects.Packet;

/// <summary>
/// Shared SSH and tool configuration for a packet bench.
/// </summary>
/// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
public abstract record PacketBenchConfig : IValidatableObject
{
    /// <summary>SSH hostname or address of the remote packet bench.</summary>
    [Required, Description("SSH hostname or address of the remote packet bench")]
    public string Host { get; init; } = string.Empty;

    /// <summary>SSH port of the remote packet bench.</summary>
    [Range(1, 65535), DefaultValue(22), Description("SSH port of the remote packet bench")]
    public int Port { get; init; } = 22;

    /// <summary>SSH username used to access the remote packet bench.</summary>
    [Required, Description("SSH username used to access the remote packet bench")]
    public string Username { get; init; } = string.Empty;

    /// <summary>SSH password used to access the remote packet bench.</summary>
    [Description("SSH password. Use Password or PrivateKeyPath")]
    public string? Password { get; init; }

    /// <summary>Local path to the SSH private key used to access the remote packet bench.</summary>
    [Description("Local path to the SSH private key. Use PrivateKeyPath or Password")]
    public string? PrivateKeyPath { get; init; }

    /// <summary>Passphrase for the SSH private key.</summary>
    [Description("Passphrase for the SSH private key")]
    public string? PrivateKeyPassphrase { get; init; }

    /// <summary>Operating system and shell used by the remote bench.</summary>
    [EnumDataType(typeof(PacketOperatingSystem)), DefaultValue(PacketOperatingSystem.Linux),
     Description("Operating system and shell used by the remote bench")]
    public PacketOperatingSystem OperatingSystem { get; init; } = PacketOperatingSystem.Linux;

    /// <summary>Remote directory used for temporary capture and replay files.</summary>
    [Required, Description("Remote directory used for temporary capture and replay files")]
    public string RemoteTempDirectory { get; init; } = "/tmp/qaas";

    /// <summary>Path or command name of dumpcap on the remote bench.</summary>
    [Required, DefaultValue("dumpcap"), Description("Path or command name of dumpcap on the remote bench")]
    public string DumpcapPath { get; init; } = "dumpcap";

    /// <summary>Path or command name of tcpreplay on the remote bench.</summary>
    [Required, DefaultValue("tcpreplay"), Description("Path or command name of tcpreplay on the remote bench")]
    public string TcpreplayPath { get; init; } = "tcpreplay";

    /// <summary>Maximum number of seconds to wait for remote tool startup and commands.</summary>
    [Range(1, 300), DefaultValue(30), Description("Seconds to wait for remote tool startup and commands")]
    public int CommandTimeoutSeconds { get; init; } = 30;

    /// <summary>Validates the remote bench authentication settings.</summary>
    /// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
    public virtual IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(Password) && string.IsNullOrWhiteSpace(PrivateKeyPath))
            yield return new ValidationResult(
                "Configure Password or PrivateKeyPath for the remote bench SSH connection.",
                [nameof(Password), nameof(PrivateKeyPath)]);

        if (!string.IsNullOrWhiteSpace(PrivateKeyPassphrase) && string.IsNullOrWhiteSpace(PrivateKeyPath))
            yield return new ValidationResult(
                "PrivateKeyPassphrase requires PrivateKeyPath.",
                [nameof(PrivateKeyPassphrase)]);
    }
}
