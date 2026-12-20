using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using System.Collections.Generic;
public static class AskPassProgram {
    public static int Main(string[] args) {
        try {
            string file=Environment.GetEnvironmentVariable("GEMINI_CREDENTIAL_FILE");
            if(String.IsNullOrEmpty(file)||!File.Exists(file))return 1;
            string prompt=String.Join(" ",args).ToLowerInvariant();
            if(prompt.Contains("authenticity")||prompt.Contains("fingerprint")||prompt.Contains("verification")||
                prompt.Contains("one-time")||prompt.Contains("otp"))return 1;
            byte[] plain=ProtectedData.Unprotect(File.ReadAllBytes(file),null,DataProtectionScope.CurrentUser);
            try{
                Dictionary<string,object> data=new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(Encoding.UTF8.GetString(plain));
                bool passphrase=prompt.Contains("passphrase");
                if(passphrase!=(Convert.ToString(data["Kind"])=="Passphrase"))return 1;
                Console.WriteLine(Convert.ToString(data["Secret"]));return 0;
            }finally{Array.Clear(plain,0,plain.Length);}
        }catch{return 1;}
    }
}
