using System;
using System.Net;
using Dalamud.Configuration;

namespace Egi;

/// <summary>
/// Persisted plugin configuration. Loaded via Dalamud's IPluginConfiguration
/// machinery; saved through IDalamudPluginInterface.SavePluginConfig.
///
/// The defaults here are deliberately conservative: loopback bind, no secret.
/// That makes the out-of-the-box experience "agent and game on the same
/// machine, talking to 127.0.0.1." Anything broader is opt-in and pairs with
/// a required Secret — see ValidateOrThrow.
/// </summary>
public sealed class Configuration : IPluginConfiguration
{
    /// <summary>Schema version for the config file. Bump on breaking shape changes.</summary>
    public int Version { get; set; } = 1;

    /// <summary>Port the bridge listens on. Default 7654.</summary>
    public int Port { get; set; } = 7654;

    /// <summary>
    /// Address the bridge binds. Default loopback. Anything other than a
    /// loopback address makes the bridge reachable from the network the
    /// chosen interface is on — which is what enables the
    /// "plugin on Windows, agent on Mac" topology — at the cost of exposing
    /// the bridge to anything else that can reach that interface. Pair with
    /// a non-empty Secret in that case; the server refuses to start otherwise.
    /// </summary>
    public string BindAddress { get; set; } = "127.0.0.1";

    /// <summary>
    /// Required pre-shared secret for the `hello` handshake. Empty disables
    /// the secret check, which is only allowed when bound to loopback.
    /// </summary>
    public string Secret { get; set; } = "";

    /// <summary>
    /// Validate the config for safety invariants. Throws with a user-readable
    /// message on violation; the plugin surfaces this through the chat log
    /// and refuses to start the server rather than crashing.
    /// </summary>
    public void ValidateOrThrow()
    {
        if (Port is < 1 or > 65535)
            throw new ArgumentException($"Port {Port} is outside the valid range 1-65535.");

        if (string.IsNullOrWhiteSpace(BindAddress))
            throw new ArgumentException("BindAddress must not be empty.");

        if (!IPAddress.TryParse(BindAddress, out var addr))
            throw new ArgumentException($"BindAddress \"{BindAddress}\" is not a valid IP address.");

        if (!IPAddress.IsLoopback(addr) && string.IsNullOrEmpty(Secret))
            throw new ArgumentException(
                $"Refusing to bind to {BindAddress} without a Secret. " +
                "A non-loopback bind exposes the bridge to anything that can reach this " +
                "machine over the network; require a secret to make that explicit.");
    }
}
