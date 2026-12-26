namespace QaaS.Framework.Protocols.ConfigurationObjects.Packet;

/// <summary>
/// Operating system used by the remote bench shell.
/// </summary>
/// <qaas-docs group="Framework APIs" subgroup="Packet bench" />
public enum PacketOperatingSystem
{
    /// <summary>Linux remote shell commands.</summary>
    Linux,

    /// <summary>Windows PowerShell remote commands.</summary>
    Windows,
}
