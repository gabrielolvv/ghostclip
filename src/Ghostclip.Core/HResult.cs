using System.Runtime.InteropServices;

namespace Ghostclip.Core;

/// <summary>What a Windows (COM) call returned.</summary>
public static class HResult
{
    /// <summary>
    /// Throws a <see cref="COMException"/> for any failure. .NET's own <see cref="Marshal.ThrowExceptionForHR(int)"/> picks
    /// a type by the code: a microphone turned off in Windows' privacy settings is an UnauthorizedAccessException, and
    /// one more code would be another type that nobody expects.
    /// </summary>
    public static void Check(int hr)
    {
        if (hr < 0) throw new COMException(Marshal.GetExceptionForHR(hr)?.Message ?? $"Error 0x{hr:X8}.", hr);
    }
}
