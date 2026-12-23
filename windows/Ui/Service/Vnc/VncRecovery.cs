// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using _1RM.Service.Ssh;
using Renci.SshNet.Common;

namespace _1RM.Service.Vnc;

// One budget across socket attempts. Handshake success and pseudo-rectangles are not frame delivery.
internal sealed class VncRecovery
{
    internal sealed record Retry(int Attempt, int Seconds);
    private static readonly int[] Delays = [1, 2, 4, 8, 12];
    private int _attempts;
    private bool _established;

    internal void Reset() { _attempts = 0; _established = false; }
    internal void Delivered() { _attempts = 0; _established = true; }

    internal Retry? Next(Exception failure, bool cancelled = false)
    {
        if (cancelled || !_established || _attempts == Delays.Length || !Transient(failure))
        {
            Reset();
            return null;
        }
        return new Retry(_attempts + 1, Delays[_attempts++]);
    }

    private static bool Transient(Exception failure)
    {
        if (failure is not (IOException or SocketException or TimeoutException or SshConnectionException)) return false;
        for (Exception? error = failure; error != null; error = error.InnerException)
        {
            if (error is VncLoginRequired or AuthenticationException or CryptographicException or InvalidDataException
                or SshFingerprintRequired or SshHostTrustException or SshAuthenticationException or SshLoginFailed
                or OperationCanceledException or ObjectDisposedException or FileNotFoundException or DirectoryNotFoundException)
                return false;
        }
        return true;
    }
}
