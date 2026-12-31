using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TimeCraft;

// x64 JOBOBJECT_EXTENDED_LIMIT_INFORMATION. No inheritable handle to the job
// is passed to the child, so the process tree cannot outlive this viewer.
internal sealed class RenderGroup : IDisposable
{
    [StructLayout(LayoutKind.Explicit,Size=144)]
    struct Limits { [FieldOffset(16)] public uint Flags; }

    [DllImport("kernel32.dll",SetLastError=true)]
    static extern SafeFileHandle CreateJobObjectW(IntPtr attributes,IntPtr name);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool SetInformationJobObject(SafeFileHandle job,int infoClass,ref Limits limits,uint length);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool AssignProcessToJobObject(SafeFileHandle job,SafeProcessHandle process);

    readonly SafeFileHandle handle=CreateJobObjectW(IntPtr.Zero,IntPtr.Zero);
    public RenderGroup()
    {
        const int JobObjectExtendedLimitInformation=9;
        const uint KillOnJobClose=0x2000;
        var limits=new Limits{Flags=KillOnJobClose};
        if(handle.IsInvalid || !SetInformationJobObject(handle,JobObjectExtendedLimitInformation,ref limits,(uint)Marshal.SizeOf<Limits>()))
        {
            var error=new Win32Exception();
            handle.Dispose();
            throw error;
        }
    }
    public void Attach(Process process)
    {
        if(!AssignProcessToJobObject(handle,process.SafeHandle))throw new Win32Exception();
    }
    public void Dispose()=>handle.Dispose();
}
