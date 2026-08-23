using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Cla.Supervisor;

public sealed class WindowsJob : IDisposable
{
    private IntPtr _handle;
    public WindowsJob()
    {
        if(!OperatingSystem.IsWindows())return;
        _handle=CreateJobObject(IntPtr.Zero,null); if(_handle==IntPtr.Zero)throw new Win32Exception(Marshal.GetLastWin32Error());
        var info=new JOBOBJECT_EXTENDED_LIMIT_INFORMATION(); info.BasicLimitInformation.LimitFlags=JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        var len=Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>(); var p=Marshal.AllocHGlobal(len);
        try{Marshal.StructureToPtr(info,p,false);if(!SetInformationJobObject(_handle,JobObjectInfoType.ExtendedLimitInformation,p,(uint)len))throw new Win32Exception(Marshal.GetLastWin32Error());}finally{Marshal.FreeHGlobal(p);}
    }
    public void Assign(Process process){if(!OperatingSystem.IsWindows())return;if(!AssignProcessToJobObject(_handle,process.Handle))throw new Win32Exception(Marshal.GetLastWin32Error());}
    public void Kill(){if(!OperatingSystem.IsWindows())return;if(_handle!=IntPtr.Zero){CloseHandle(_handle);_handle=IntPtr.Zero;}}
    public void Dispose()=>Kill();

    const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE=0x00002000;
    enum JobObjectInfoType{ExtendedLimitInformation=9}
    [StructLayout(LayoutKind.Sequential)] struct JOBOBJECT_BASIC_LIMIT_INFORMATION{public long PerProcessUserTimeLimit,PerJobUserTimeLimit;public uint LimitFlags;public UIntPtr MinimumWorkingSetSize,MaximumWorkingSetSize;public uint ActiveProcessLimit;public UIntPtr Affinity;public uint PriorityClass,SchedulingClass;}
    [StructLayout(LayoutKind.Sequential)] struct IO_COUNTERS{public ulong ReadOperationCount,WriteOperationCount,OtherOperationCount,ReadTransferCount,WriteTransferCount,OtherTransferCount;}
    [StructLayout(LayoutKind.Sequential)] struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION{public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;public IO_COUNTERS IoInfo;public UIntPtr ProcessMemoryLimit,JobMemoryLimit,PeakProcessMemoryUsed,PeakJobMemoryUsed;}
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern IntPtr CreateJobObject(IntPtr lpJobAttributes,string? name);
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool SetInformationJobObject(IntPtr hJob,JobObjectInfoType infoType,IntPtr lpJobObjectInfo,uint cbJobObjectInfoLength);
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool AssignProcessToJobObject(IntPtr job,IntPtr process);
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool CloseHandle(IntPtr hObject);
}
