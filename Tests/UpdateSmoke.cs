using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace GeminiTunnelManager {
    static class UpdateSmoke {
        static int checks; static string packageVersion;
        static void Check(bool pass,string message){if(!pass)throw new Exception(message);checks++;}
        static void Reject(Action action,string message){bool rejected=false;try{action();}catch{rejected=true;}Check(rejected,message);}
        static string ReleaseJson(string tag="v1.3.0"){
            string filename="Gemini-Tunnel-Manager-"+tag+"-win-x64.zip";
            return AppUpdates.Serialize(new GitHubRelease{tag_name=tag,assets=new ReleaseAsset[]{
                new ReleaseAsset{name=filename,state="uploaded",size=100,digest="sha256:"+new string('a',64),browser_download_url="https://github.com/"+AppUpdates.Repository+"/releases/download/"+tag+"/"+filename},
                new ReleaseAsset{name="SHA256SUMS",state="uploaded",size=100,browser_download_url="https://github.com/"+AppUpdates.Repository+"/releases/download/"+tag+"/SHA256SUMS"}}});
        }
        static Dictionary<string,string> Snapshot(string root){return Directory.GetFiles(root,"*",SearchOption.AllDirectories).ToDictionary(p=>p.Substring(root.Length+1),p=>AppUpdates.HashFile(p),StringComparer.OrdinalIgnoreCase);}
        static void Same(Dictionary<string,string> expected,string root){Dictionary<string,string> actual=Snapshot(root);Check(actual.Count==expected.Count,"Unexpected created/deleted target files");foreach(var item in expected)Check(actual.ContainsKey(item.Key)&&actual[item.Key]==item.Value,"Target changed: "+item.Key);}
        static void UserFiles(string root){foreach(string file in new string[]{"seat-servers.json","seat-server.txt","UserData/Credentials/account.dat","ChromeProfile/Default/Cookies","Logs/cluster.log","notes.txt"}){string path=Path.Combine(root,file);Directory.CreateDirectory(Path.GetDirectoryName(path));File.WriteAllText(path,"user data: "+file);}}
        static void Manifest(string stage){
            ReleaseManifest manifest=new ReleaseManifest{version=packageVersion,platform="windows-x64",files=AppUpdates.PayloadFiles.Select(p=>new ManifestFile{path=p,sha256=AppUpdates.HashFile(Path.Combine(stage,p))}).ToArray()};
            File.WriteAllText(Path.Combine(stage,"release-manifest.json"),AppUpdates.Serialize(manifest));
        }
        static void Main(string[] args){
            string root=Path.GetFullPath(Path.Combine(Path.GetTempPath(),"GeminiUpdateTests-"+Guid.NewGuid().ToString("N")));
            string prefix=Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar;
            if(!root.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))throw new Exception("Unsafe test directory");
            Directory.CreateDirectory(root);packageVersion=System.Diagnostics.FileVersionInfo.GetVersionInfo(args[0]).ProductVersion;
            try{
                Check(AppUpdates.StableVersion("1.10.0")>AppUpdates.StableVersion("v1.9.9"),"Versions compared as text");
                foreach(string bad in new string[]{"1.2.3-rc.1","1.2.3+dev","1.2","01.2.3","1.2.3/../x","1.2.3\n","999999999.1.0"})Reject(()=>AppUpdates.StableVersion(bad),"Invalid version accepted: "+bad);
                Check(AppUpdates.ParseRelease(ReleaseJson(),"1.2.0").Available,"New release not detected");
                Check(!AppUpdates.ParseRelease(ReleaseJson(),"1.3.0").Available,"Equal release offered");
                Check(!AppUpdates.ParseRelease(ReleaseJson(),"2.0.0").Available,"Downgrade offered");
                GitHubRelease metadata=AppUpdates.Json<GitHubRelease>(ReleaseJson());metadata.prerelease=true;
                Reject(()=>AppUpdates.ParseRelease(AppUpdates.Serialize(metadata),"1.2.0"),"Prerelease accepted");metadata.prerelease=false;metadata.draft=true;
                Reject(()=>AppUpdates.ParseRelease(AppUpdates.Serialize(metadata),"1.2.0"),"Draft accepted");metadata.draft=false;
                metadata.assets[0].browser_download_url="https://github.com/another/repo/releases/download/v1.3.0/evil.zip";
                Reject(()=>AppUpdates.ParseRelease(AppUpdates.Serialize(metadata),"1.2.0"),"Different repository download accepted");
                metadata=AppUpdates.Json<GitHubRelease>(ReleaseJson());metadata.assets=metadata.assets.Concat(new[]{metadata.assets[0]}).ToArray();
                Reject(()=>AppUpdates.ParseRelease(AppUpdates.Serialize(metadata),"1.2.0"),"Duplicate release asset accepted");
                string hash=new string('a',64);Check(AppUpdates.ExpectedChecksum(hash+"  app.zip\r\n","app.zip")==hash,"Checksum format rejected");
                Reject(()=>AppUpdates.ExpectedChecksum(hash+"  app.zip\n"+hash+"  app.zip","app.zip"),"Ambiguous checksum accepted");
                Reject(()=>AppUpdates.ExpectedChecksum(hash+"  other.zip","app.zip"),"Wrong checksum filename accepted");
                string encoded=Convert.ToBase64String(Encoding.UTF8.GetBytes("[\"colglx2002\"]"));
                Check(AppUpdates.DecodeResume(encoded,new[]{"colglx1200","colglx2002","colglx2003"}).SequenceEqual(new[]{"colglx2002"}),"Resume list changed");
                Reject(()=>AppUpdates.DecodeResume(encoded,new[]{"colglx1200"}),"Unknown resume target accepted");
                Reject(()=>AppUpdates.DecodeResume(Convert.ToBase64String(Encoding.UTF8.GetBytes("[\"x\",\"x\"]")),new[]{"x"}),"Duplicate resume target accepted");
                string stage=Path.Combine(root,"stage");Directory.CreateDirectory(stage);
                foreach(string file in AppUpdates.PayloadFiles){string path=Path.Combine(stage,file);Directory.CreateDirectory(Path.GetDirectoryName(path));if(file=="Gemini Tunnel Manager.exe")File.Copy(args[0],path);else File.WriteAllText(path,"release data: "+file);}
                Manifest(stage);AppUpdates.VerifyStage(stage,packageVersion);checks++;
                string zip=Path.Combine(root,"release.zip");ZipFile.CreateFromDirectory(stage,zip);
                string extracted=Path.Combine(root,"extracted");AppUpdates.Stage(zip,extracted,packageVersion);checks++;
                string target=Path.Combine(root,"target");UserFiles(target);Dictionary<string,string> user=Snapshot(target);
                AppUpdates.Apply(extracted,target,packageVersion,Path.Combine(root,"backup-success"));
                foreach(var item in user)Check(AppUpdates.HashFile(Path.Combine(target,item.Key))==item.Value,"User settings changed: "+item.Key);
                foreach(string file in AppUpdates.PayloadFiles)Check(AppUpdates.HashFile(Path.Combine(target,file))==AppUpdates.HashFile(Path.Combine(stage,file)),"Payload not installed: "+file);
                string rollback=Path.Combine(root,"rollback-target");UserFiles(rollback);File.WriteAllText(Path.Combine(rollback,"Gemini Tunnel Manager.exe"),"old binary");
                Dictionary<string,string> before=Snapshot(rollback);
                Reject(()=>AppUpdates.Apply(extracted,rollback,packageVersion,Path.Combine(root,"backup-failure"),count=>{if(count==3)throw new IOException("Simulated interrupted replacement");}),"Simulated update did not fail");Same(before,rollback);
                File.AppendAllText(Path.Combine(extracted,"README.md"),"changed");
                Reject(()=>AppUpdates.Apply(extracted,rollback,packageVersion,Path.Combine(root,"backup-invalid")),"Tampered payload installed");Same(before,rollback);
                foreach(string entry in new string[]{"../seat-servers.json","seat-servers.json","UserData/Credentials/key.dat","ServerPackage\\escape.txt"}){
                    string unsafeZip=Path.Combine(root,Guid.NewGuid().ToString("N")+".zip");
                    using(ZipArchive archive=ZipFile.Open(unsafeZip,ZipArchiveMode.Create))using(StreamWriter writer=new StreamWriter(archive.CreateEntry(entry).Open()))writer.Write("bad");
                    Reject(()=>AppUpdates.Stage(unsafeZip,Path.Combine(root,Guid.NewGuid().ToString("N")),"1.2.0"),"Unsafe archive entry accepted: "+entry);
                }
                string wrongVersion=Path.Combine(root,"wrong-version");Reject(()=>AppUpdates.Stage(zip,wrongVersion,new Version(AppUpdates.StableVersion(packageVersion).Major,AppUpdates.StableVersion(packageVersion).Minor,AppUpdates.StableVersion(packageVersion).Build+1).ToString(3)),"Manifest/executable version mismatch accepted");
                Console.WriteLine("PASS: "+checks+" updater assertions: stable releases, trusted assets, checksums, unsafe archives, settings preservation, rollback and tunnel resume.");
            }finally{Directory.Delete(root,true);}
        }
    }
}
