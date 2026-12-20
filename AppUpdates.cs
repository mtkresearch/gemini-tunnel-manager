using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace GeminiTunnelManager {
    public sealed class ReleaseAsset {public string name,browser_download_url,digest,state;public long size;}
    public sealed class GitHubRelease {public string tag_name,html_url;public bool draft,prerelease;public ReleaseAsset[] assets;}
    public sealed class AppRelease {
        public string Version,Tag,Page;
        public ReleaseAsset Zip,Sums;
        public bool Available;
    }
    public sealed class ManifestFile {public string path,sha256;}
    public sealed class ReleaseManifest {public string version,platform;public ManifestFile[] files;}
    public sealed class UpdateJob {
        public string Target,Stage,Version,ParentExecutable,ParentStartUtc;
        public int ParentPid;
        public string[] Resume;
    }
    public static class AppUpdates {
        public const string Repository="mtkresearch/gemini-tunnel-manager";
        const string Prefix="https://github.com/"+Repository+"/releases/";
        const long MaxZip=64*1024*1024,MaxExpanded=128*1024*1024;
        public static readonly string[] PayloadFiles={"Gemini Tunnel Manager.exe","GeminiUpdater.exe","GeminiSshAskPass.exe","Gemini.ico",
            "Seat_Ssh.ps1","Install.ps1","Install.cmd","Start.cmd","seat-servers.example.json","README.md",
            "ServerPackage/antigravity-server.tar.gz","ServerPackage/antigravity-server.tar.gz.sha256","ServerPackage/cli_updates.py"};
        static readonly HashSet<string> allowed=new HashSet<string>(PayloadFiles,StringComparer.OrdinalIgnoreCase);
        public static Version StableVersion(string text){
            if(!Regex.IsMatch(text??"",@"\Av?(0|[1-9][0-9]{0,7})\.(0|[1-9][0-9]{0,7})\.(0|[1-9][0-9]{0,7})\z"))throw new InvalidDataException("Expected a stable version such as 1.2.0.");
            return new Version(text.TrimStart('v'));
        }
        public static string HashFile(string path){using(SHA256 hash=SHA256.Create())using(Stream source=File.OpenRead(path))return BitConverter.ToString(hash.ComputeHash(source)).Replace("-","").ToLowerInvariant();}
        public static T Json<T>(string value){return new JavaScriptSerializer{MaxJsonLength=1048576}.Deserialize<T>(value);}
        public static string Serialize(object value){return new JavaScriptSerializer().Serialize(value);}
        public static string[] DecodeResume(string encoded,string[] known){
            if(encoded==null||encoded.Length>4096)throw new InvalidDataException("Invalid tunnel resume request.");
            string[] names=Json<string[]>(Encoding.UTF8.GetString(Convert.FromBase64String(encoded)));
            if(names==null||names.Length>3||names.Distinct().Count()!=names.Length||names.Any(n=>!known.Contains(n)))throw new InvalidDataException("Unknown tunnel in resume request.");
            return names;
        }
        static void CheckNetworkUri(Uri uri){
            bool github=uri.Host=="github.com"&&uri.AbsolutePath.StartsWith("/"+Repository+"/releases/download/",StringComparison.Ordinal);
            bool api=uri.Host=="api.github.com"&&uri.AbsolutePath.StartsWith("/repos/"+Repository+"/",StringComparison.Ordinal);
            bool cdn=new string[]{"release-assets.githubusercontent.com","objects.githubusercontent.com","objects-origin.githubusercontent.com"}.Contains(uri.Host);
            if(uri.Scheme!="https"||!uri.IsDefaultPort||uri.UserInfo.Length!=0||!(github||api||cdn))throw new InvalidDataException("Unexpected GitHub update URL.");
        }
        static UpdateHttp.Reply Get(Uri address,int maximum,long start=-1,long end=-1){
            for(int attempt=0;attempt<6;attempt++){
                CheckNetworkUri(address);UpdateHttp.Reply reply=UpdateHttp.Get(address,maximum,start,end);
                if(reply.Status>=300&&reply.Status<400){
                    if(String.IsNullOrEmpty(reply.Location))throw new IOException("Update redirect has no destination.");
                    address=new Uri(address,reply.Location);continue;
                }
                if(reply.Status<200||reply.Status>=300)throw new IOException("GitHub update request returned HTTP "+reply.Status+". Retry later.");
                return reply;
            }
            throw new IOException("Too many update redirects.");
        }
        static byte[] ReadLimited(Stream input,int maximum){
            using(MemoryStream output=new MemoryStream()){
                byte[] block=new byte[8192];int count;
                while((count=input.Read(block,0,block.Length))>0){if(output.Length+count>maximum)throw new InvalidDataException("Update response is too large.");output.Write(block,0,count);}
                return output.ToArray();
            }
        }
        public static AppRelease ParseRelease(string json,string current){
            GitHubRelease release=Json<GitHubRelease>(json);
            if(release==null||release.draft||release.prerelease)throw new InvalidDataException("No stable release was returned.");
            Version version=StableVersion(release.tag_name);string normal=version.ToString(3);
            string name="Gemini-Tunnel-Manager-v"+normal+"-win-x64.zip";
            ReleaseAsset[] files=release.assets??new ReleaseAsset[0];
            Func<string,ReleaseAsset> get=filename=>{
                ReleaseAsset[] matches=files.Where(a=>a!=null&&a.name==filename).ToArray();
                if(matches.Length!=1)throw new InvalidDataException("Release asset is missing or duplicated: "+filename);
                ReleaseAsset asset=matches[0];
                string expected=Prefix+"download/"+Uri.EscapeDataString(release.tag_name)+"/"+Uri.EscapeDataString(filename);
                if(asset.browser_download_url!=expected||asset.state!="uploaded"||asset.size<=0||asset.size>MaxZip)throw new InvalidDataException("Invalid release download metadata.");
                if(!String.IsNullOrEmpty(asset.digest)&&!Regex.IsMatch(asset.digest,@"^sha256:[0-9a-fA-F]{64}$"))throw new InvalidDataException("Invalid release asset digest.");
                return asset;
            };
            return new AppRelease{Version=normal,Tag=release.tag_name,Page=Prefix+"tag/"+Uri.EscapeDataString(release.tag_name),
                Available=version>StableVersion(current),Zip=get(name),Sums=get("SHA256SUMS")};
        }
        public static AppRelease Latest(string current){
            return ParseRelease(Encoding.UTF8.GetString(Get(new Uri("https://api.github.com/repos/"+Repository+"/releases/latest"),1048576).Body),current);
        }
        public static string ExpectedChecksum(string sums,string filename){
            string[] matches=sums.Split('\n').Select(x=>Regex.Match(x.Trim(),@"^([0-9a-fA-F]{64})\s+\*?(.+)$"))
                .Where(m=>m.Success&&m.Groups[2].Value==filename).Select(m=>m.Groups[1].Value.ToLowerInvariant()).ToArray();
            if(matches.Length!=1)throw new InvalidDataException("Release checksum is missing or ambiguous.");return matches[0];
        }
        public static string Download(AppRelease release,string directory,Action<string> progress){
            Directory.CreateDirectory(directory);byte[] sums;
            sums=Get(new Uri(release.Sums.browser_download_url),32768).Body;
            string expected=ExpectedChecksum(Encoding.UTF8.GetString(sums),release.Zip.name);
            if(!String.IsNullOrEmpty(release.Zip.digest)&&!release.Zip.digest.Equals("sha256:"+expected,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("GitHub asset digest differs from SHA256SUMS.");
            string zip=Path.Combine(directory,"update.zip");
            using(Stream output=new FileStream(zip,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                for(long start=0;start<release.Zip.size;start+=12000){
                    long end=Math.Min(start+11999,release.Zip.size-1);
                    UpdateHttp.Reply response=Get(new Uri(release.Zip.browser_download_url),(int)MaxZip,start,end);
                    if(response.Status==200&&start==0){
                        if(response.Body.LongLength!=release.Zip.size)throw new IOException("Incomplete release download.");output.Write(response.Body,0,response.Body.Length);break;
                    }
                    if(response.Status!=206||response.Range!="bytes "+start+"-"+end+"/"+release.Zip.size)throw new IOException("Unexpected update download range.");
                    byte[] block=response.Body;if(block.LongLength!=end-start+1)throw new IOException("Incomplete update download range.");output.Write(block,0,block.Length);
                    if(progress!=null)progress("Downloading update · "+((end+1)*100/release.Zip.size)+"%");
                }
            }
            if(HashFile(zip)!=expected)throw new InvalidDataException("Update ZIP checksum mismatch.");
            if(progress!=null)progress("Verifying the release package…");
            string stage=Path.Combine(directory,"payload");Stage(zip,stage,release.Version);return stage;
        }
        public static ReleaseManifest VerifyStage(string directory,string version){
            ReleaseManifest manifest=Json<ReleaseManifest>(File.ReadAllText(Path.Combine(directory,"release-manifest.json")));
            if(manifest==null||manifest.platform!="windows-x64"||StableVersion(manifest.version)!=StableVersion(version)||manifest.files==null||manifest.files.Length>PayloadFiles.Length)throw new InvalidDataException("Unexpected release manifest.");
            HashSet<string> found=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(ManifestFile file in manifest.files){
                if(file==null||!allowed.Contains(file.path??"")||!found.Add(file.path)||!Regex.IsMatch(file.sha256??"",@"^[0-9a-fA-F]{64}$"))throw new InvalidDataException("Unsafe or duplicated update file.");
                if(!HashFile(Path.Combine(directory,file.path)).Equals(file.sha256,StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("Update file checksum mismatch: "+file.path);
            }
            foreach(string required in PayloadFiles){
                bool legacy=StableVersion(version)<new Version(1,2,0)&&(required=="GeminiUpdater.exe"||required=="ServerPackage/cli_updates.py");
                if(!legacy&&!found.Contains(required))throw new InvalidDataException("Required update file is missing: "+required);
            }
            string product=FileVersionInfo.GetVersionInfo(Path.Combine(directory,"Gemini Tunnel Manager.exe")).ProductVersion;
            if(StableVersion(product)!=StableVersion(version))throw new InvalidDataException("Update executable version mismatch.");
            return manifest;
        }
        public static void Stage(string zip,string directory,string version){
            if(Directory.Exists(directory)&&Directory.EnumerateFileSystemEntries(directory).Any())throw new IOException("Update staging directory must be empty.");
            Directory.CreateDirectory(directory);HashSet<string> seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);long expanded=0;
            using(ZipArchive archive=ZipFile.OpenRead(zip))foreach(ZipArchiveEntry entry in archive.Entries){
                string name=entry.FullName.Replace('\\','/');
                if(name=="ServerPackage/"&&entry.Length==0)continue;
                if((name!="release-manifest.json"&&!allowed.Contains(name))||!seen.Add(name)||entry.Length<0||
                    (expanded+=entry.Length)>MaxExpanded||((entry.ExternalAttributes>>16)&0xF000)==0xA000)throw new InvalidDataException("Unsafe update archive entry: "+name);
                string target=Path.Combine(directory,name);Directory.CreateDirectory(Path.GetDirectoryName(target));
                using(Stream input=entry.Open())using(Stream output=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                    byte[] content=ReadLimited(input,(int)entry.Length);
                    if(content.LongLength!=entry.Length)throw new InvalidDataException("Update entry size mismatch.");output.Write(content,0,content.Length);
                }
            }
            VerifyStage(directory,version);
        }
        public static void Apply(string stage,string target,string version,string backup,Action<int> afterWrite=null){
            ReleaseManifest manifest=VerifyStage(stage,version);
            string[] files=manifest.files.Select(f=>f.path).Concat(new string[]{"release-manifest.json"}).ToArray();
            if(Directory.Exists(backup))throw new IOException("Update backup already exists.");
            Directory.CreateDirectory(backup);HashSet<string> existed=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(string file in files){string path=Path.Combine(target,file);if(File.Exists(path)){existed.Add(file);string copy=Path.Combine(backup,file);Directory.CreateDirectory(Path.GetDirectoryName(copy));File.Copy(path,copy);}}
            int writes=0;List<string> changed=new List<string>();
            try{
                foreach(string file in files){
                    string path=Path.Combine(target,file);Directory.CreateDirectory(Path.GetDirectoryName(path));
                    string temporary=path+".update-"+Guid.NewGuid().ToString("N")+".tmp";
                    try{File.Copy(Path.Combine(stage,file),temporary);if(File.Exists(path))File.Replace(temporary,path,null);else File.Move(temporary,path);}
                    finally{if(File.Exists(temporary))File.Delete(temporary);}
                    changed.Add(file);if(afterWrite!=null)afterWrite(++writes);
                }
            }catch{
                List<Exception> errors=new List<Exception>();
                foreach(string file in changed.AsEnumerable().Reverse())try{
                    string path=Path.Combine(target,file);
                    if(existed.Contains(file))File.Copy(Path.Combine(backup,file),path,true);else File.Delete(path);
                }catch(Exception error){errors.Add(error);}
                if(errors.Count>0)throw new AggregateException("Update failed and rollback needs attention. Original program files are in "+backup,errors);
                throw;
            }
        }
    }
}
