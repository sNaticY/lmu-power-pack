param([string]$Manifest = "$env:LOCALAPPDATA\Temp\opencode\lmu-context-bridge\latest.json")
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class ContextBridgeGuards
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint Entry(IntPtr config);
    public static string Run(string path)
    {
        IntPtr module=NativeLibrary.Load(path),config=Marshal.AllocHGlobal(1104);
        try
        {
            var entry=Marshal.GetDelegateForFunctionPointer<Entry>(NativeLibrary.GetExport(module,"LmuContextRequest"));
            if(entry(IntPtr.Zero)!=10) throw new Exception("Null guard failed");
            var bytes=new byte[1104];
            BitConverter.GetBytes(0x4c4d554342303032UL).CopyTo(bytes,0);
            BitConverter.GetBytes((ushort)12345).CopyTo(bytes,12);
            BitConverter.GetBytes((ushort)1).CopyTo(bytes,14);
            for(int i=16;i<80;i++) bytes[i]=(byte)'a';
            Marshal.Copy(bytes,0,config,bytes.Length);
            if(entry(config)!=11) throw new Exception("PID guard failed");
            BitConverter.GetBytes((uint)Environment.ProcessId).CopyTo(bytes,8);
            Marshal.Copy(bytes,0,config,bytes.Length);
            if(entry(config)!=13 || entry(config)!=13) throw new Exception("Host guard/retry failed");
            BitConverter.GetBytes((ushort)6).CopyTo(bytes,14);
            Marshal.Copy(bytes,0,config,bytes.Length);
            if(entry(config)!=11) throw new Exception("Command allowlist failed");
            return "PASS: null config, PID, unknown host/retry and command allowlist; no hook installed";
        }
        finally { Marshal.FreeHGlobal(config);NativeLibrary.Free(module); }
    }
}
'@
$artifact = Get-Content $Manifest -Raw | ConvertFrom-Json
if ((Get-FileHash $artifact.path -Algorithm SHA256).Hash -ne $artifact.sha256) { throw 'DLL hash changed' }
[ContextBridgeGuards]::Run($artifact.path)
