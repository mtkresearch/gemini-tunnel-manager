using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace GeminiTunnelManager {
    // Native WinHTTP honors Windows TLS/certificate and proxy policy. No certificate-ignore flags are set.
    public static class UpdateHttp {
        public sealed class Reply {public int Status;public string Location,Range;public byte[] Body;}
        public sealed class InternetHandle:SafeHandleZeroOrMinusOneIsInvalid {
            public InternetHandle():base(true){}
            protected override bool ReleaseHandle(){return WinHttpCloseHandle(handle);}
        }
        [DllImport("winhttp.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern InternetHandle WinHttpOpen(string agent,uint access,string proxy,string bypass,uint flags);
        [DllImport("winhttp.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern InternetHandle WinHttpConnect(InternetHandle session,string server,ushort port,uint reserved);
        [DllImport("winhttp.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern InternetHandle WinHttpOpenRequest(InternetHandle connection,string verb,string path,string version,string referer,IntPtr accept,uint flags);
        [DllImport("winhttp.dll",SetLastError=true)]static extern bool WinHttpSetTimeouts(InternetHandle handle,int resolve,int connect,int send,int receive);
        [DllImport("winhttp.dll",SetLastError=true)]static extern bool WinHttpSetOption(InternetHandle handle,uint option,ref uint value,uint size);
        [DllImport("winhttp.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool WinHttpSendRequest(InternetHandle request,string headers,uint headersLength,IntPtr optional,uint optionalLength,uint total,IntPtr context);
        [DllImport("winhttp.dll",SetLastError=true)]static extern bool WinHttpReceiveResponse(InternetHandle request,IntPtr reserved);
        [DllImport("winhttp.dll",CharSet=CharSet.Unicode,SetLastError=true)]static extern bool WinHttpQueryHeaders(InternetHandle request,uint level,string name,StringBuilder value,ref uint length,IntPtr index);
        [DllImport("winhttp.dll",SetLastError=true)]static extern bool WinHttpReadData(InternetHandle request,[Out]byte[] buffer,uint wanted,out uint count);
        [DllImport("winhttp.dll",SetLastError=true)]static extern bool WinHttpCloseHandle(IntPtr handle);
        static void Require(bool result){if(!result)throw new Win32Exception(Marshal.GetLastWin32Error());}
        static void Require(InternetHandle handle){if(handle.IsInvalid)throw new Win32Exception(Marshal.GetLastWin32Error());}
        static string Header(InternetHandle request,uint kind,string name){
            uint length=0;
            if(!WinHttpQueryHeaders(request,kind,name,null,ref length,IntPtr.Zero)){
                int error=Marshal.GetLastWin32Error();if(error==12150)return "";if(error!=122)throw new Win32Exception(error);
            }
            if(length>65536)throw new InvalidDataException("Update response header is too large.");
            StringBuilder text=new StringBuilder((int)length/2+1);Require(WinHttpQueryHeaders(request,kind,name,text,ref length,IntPtr.Zero));return text.ToString();
        }
        public static Reply Get(Uri address,int maximum,long start=-1,long end=-1){
            if(address.Scheme!="https"||!address.IsDefaultPort||address.UserInfo.Length!=0)throw new InvalidDataException("Updater requests require HTTPS.");
            using(InternetHandle session=WinHttpOpen("GeminiTunnelManager",4,null,null,0)){
                Require(session);Require(WinHttpSetTimeouts(session,20000,20000,25000,25000));
                using(InternetHandle connection=WinHttpConnect(session,address.Host,443,0)){
                    Require(connection);
                    using(InternetHandle request=WinHttpOpenRequest(connection,"GET",address.PathAndQuery,null,null,IntPtr.Zero,0x00800000)){
                        Require(request);uint redirectNever=0;Require(WinHttpSetOption(request,88,ref redirectNever,4));
                        string headers="Accept: "+(address.Host=="api.github.com"?"application/vnd.github+json":"application/octet-stream")+"\r\n";
                        if(start>=0)headers+="Range: bytes="+start+"-"+end+"\r\n";
                        Require(WinHttpSendRequest(request,headers,(uint)headers.Length,IntPtr.Zero,0,0,IntPtr.Zero));Require(WinHttpReceiveResponse(request,IntPtr.Zero));
                        int status=Int32.Parse(Header(request,19,null));
                        Reply reply=new Reply{Status=status,Location=Header(request,65535,"Location"),Range=Header(request,65535,"Content-Range"),Body=new byte[0]};
                        if(status<200||status>=300)return reply;
                        int limit=status==206&&start>=0?(int)Math.Min(maximum,end-start+1):maximum;
                        long length;if(Int64.TryParse(Header(request,65535,"Content-Length"),out length)&&length>limit)throw new InvalidDataException("Update response is too large.");
                        Stopwatch elapsed=Stopwatch.StartNew();
                        using(MemoryStream body=new MemoryStream()){
                            byte[] buffer=new byte[8192];uint count;
                            while(true){
                                if(elapsed.Elapsed.TotalSeconds>120)throw new TimeoutException("Update download timed out.");
                                Require(WinHttpReadData(request,buffer,(uint)buffer.Length,out count));if(count==0)break;
                                if(body.Length+count>limit)throw new InvalidDataException("Update response is too large.");body.Write(buffer,0,(int)count);
                            }
                            reply.Body=body.ToArray();return reply;
                        }
                    }
                }
            }
        }
    }
}
