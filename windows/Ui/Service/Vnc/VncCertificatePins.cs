// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Security.Authentication;
using _1RM.Service.Scrcpy;

namespace _1RM.Service.Vnc;

internal sealed class VncPinRequired(string key, string? previous, string presented) : AuthenticationException("请核对 VNC TLS 证书。")
{
    internal string Key { get; } = key;
    internal string? Previous { get; } = previous;
    internal string Presented { get; } = presented;
}

internal sealed class VncCertificatePins(string directory, VncProfile profile) : IVncCertificateVerifier
{
    private static readonly object Gate = new();
    private readonly string _key = VncState.Digest(profile.Id + "\0" + profile.Binding);
    private string PinFile => Path.Combine(directory, "vnc-pins", _key + ".sha256");
    private string? Read()
    {
        if (!File.Exists(PinFile)) return null;
        var value = File.ReadAllText(PinFile);
        if (value.Length != 64 || Convert.FromHexString(value).Length != 32) throw new InvalidDataException();
        return value;
    }

    public bool Pinned { get { lock (Gate) return Read() != null; } }
    public void Verify(string fingerprint)
    {
        lock (Gate)
        {
            var old = Read();
            if (old != fingerprint) throw new VncPinRequired(_key, old, fingerprint);
        }
    }

    internal void Approve(VncPinRequired prompt)
    {
        lock (Gate)
        {
            if (prompt.Key != _key || Read() != prompt.Previous || Convert.FromHexString(prompt.Presented).Length != 32)
                throw new AuthenticationException("证书状态已更改，请重新连接。");
            LocalScrcpyProfiles.AtomicWrite(PinFile, prompt.Presented);
        }
    }
}
