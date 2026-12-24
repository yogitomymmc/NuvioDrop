using System;
using System.IO;
using System.Net;
using System.Text;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace NuvioDrop.Windows;

// The only persistent phone credential on the PC is a verifier.
internal sealed class PairStore(string path)
{
    internal static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal static string Code(string pin,string verifier)
    {
        string digest=Hash("NuvioDrop/1|"+pin+"|"+verifier);
        return digest[..4]+" "+digest[4..8]+" "+digest[8..12];
    }
    readonly object gate=new();
    string VerifierPath=>Path.Combine(path,"phone.bin");
    internal void Remember(string verifier)
    {
        lock(gate) {
            var value=verifier.ToUpperInvariant();
            var known=Verifiers().Where(v=>v!=value).Append(value).TakeLast(16);
            Write(VerifierPath,Encoding.ASCII.GetBytes(string.Join("\n",known)));
        }
    }
    internal bool Matches(string token)
    {
        if(token.Length!=64)return false;
        lock(gate)
        {
            try {
                var hash=Encoding.ASCII.GetBytes(Hash(token));
                bool matched=false;
                foreach(string verifier in Verifiers())
                    matched|=CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(verifier),hash);
                return matched;
            }
            catch(Exception e) when(e is IOException or CryptographicException or UnauthorizedAccessException){return false;}
        }
    }
    string[] Verifiers()=>!File.Exists(VerifierPath) ? [] :
        Encoding.ASCII.GetString(Read(VerifierPath)).Split('\n',StringSplitOptions.RemoveEmptyEntries)
            .Where(s=>s.Length==64 && s.All(Uri.IsHexDigit)).Select(s=>s.ToUpperInvariant()).ToArray();
    internal void Forget() { lock(gate) File.Delete(VerifierPath); }
    static byte[] Read(string name)=>ProtectedData.Unprotect(File.ReadAllBytes(name),null,DataProtectionScope.CurrentUser);
    void Write(string name,byte[] value)
    {
        Directory.CreateDirectory(path);
        string staged=name+"."+Guid.NewGuid().ToString("N");
        try {
            File.WriteAllBytes(staged,ProtectedData.Protect(value,null,DataProtectionScope.CurrentUser));
            File.Move(staged,name,true);
        } finally { File.Delete(staged); }
    }
    internal X509Certificate2 Identity(IPAddress address, X509Certificate2 fresh)
    {
        string file=Path.Combine(path,"identity.bin");
        if(File.Exists(file))
        {
            try {
                var old=X509CertificateLoader.LoadPkcs12(Read(file),null);
                if(old.HasPrivateKey && old.NotAfter.ToUniversalTime()>DateTime.UtcNow.AddDays(1)
                    && old.MatchesHostname(address.ToString())) return old;
                old.Dispose();
            } catch(CryptographicException) { }
        }
        var bytes=fresh.Export(X509ContentType.Pfx);
        Write(file,bytes);
        Forget();
        return X509CertificateLoader.LoadPkcs12(bytes,null);
    }
}
