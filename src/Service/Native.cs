using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace S3Drive.Service;

static class Native
{
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint QueryDosDevice(string name, char[] target, int max);

    /// <summary>Whether a drive letter is taken, without touching the drive itself.</summary>
    public static bool LetterInUse(string letter) => QueryDosDevice(letter + ":", new char[1024], 1024) != 0;

    public static bool WinFspInstalled()
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
        using var k = hklm.OpenSubKey(@"SOFTWARE\WinFsp");
        return k?.GetValue("InstallDir") is string dir && Directory.Exists(dir);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong Io0, Io1, Io2, Io3, Io4, Io5;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateJobObject(nint attrs, string? name);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool SetInformationJobObject(nint job, int cls, ref ExtendedLimits info, int len);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool AssignProcessToJobObject(nint job, nint process);

    static readonly Lazy<nint> Job = new(() =>
    {
        var h = CreateJobObject(0, null);
        var l = new ExtendedLimits { Basic = { LimitFlags = 0x2000 } }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (h == 0 || !SetInformationJobObject(h, 9, ref l, Marshal.SizeOf<ExtendedLimits>())) throw new Win32Exception();
        return h;
    });

    /// <summary>Ties a child to this process, so no orphan rclone holds a drive letter if the service dies.</summary>
    public static void KillWithUs(Process p)
    {
        if (!AssignProcessToJobObject(Job.Value, p.Handle) && !p.HasExited) throw new Win32Exception();
    }
}
