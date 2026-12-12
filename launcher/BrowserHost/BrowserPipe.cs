using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace UltimateAiPlayer.Browser;

internal static partial class BrowserPipe
{
    public static string LocalName
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            using var process = Process.GetCurrentProcess();
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity.User?.Value
                ?? throw new UnauthorizedAccessException()));
            return $"UltimateAIPlayer-Browser-{Convert.ToHexString(hash.AsSpan(0, 16))}-{process.SessionId}";
        }
    }

    public static NamedPipeClientStream Client() => new(".", LocalName, PipeDirection.InOut,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);

    public static NamedPipeServerStream Server() => new(LocalName, PipeDirection.InOut, 1,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    public static bool SameUserPeer(PipeStream pipe, bool server)
    {
        uint pid;
        if (!(server ? GetNamedPipeClientProcessId(pipe.SafePipeHandle, out pid) :
                GetNamedPipeServerProcessId(pipe.SafePipeHandle, out pid)))
            return false;

        // Verify the SID independently of TokenOwner. Elevated Windows accounts may
        // share Administrators as TokenOwner, which is not a user identity.
        using var process = OpenProcess(0x1000, false, pid);
        if (process.IsInvalid || !OpenProcessToken(process, 0x0008, out var token))
            return false;
        using (token)
        {
            using var caller = new WindowsIdentity(token.DangerousGetHandle());
            using var current = WindowsIdentity.GetCurrent();
            return current.User is { } user && caller.User is { } peer && user.Equals(peer);
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
}
