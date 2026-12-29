using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

// The peer receives only the short-lived public key in the synthetic request.
// Use the same Windows AEAD and key wrapping as Compute, with separate purposes.
internal static class PrivateReturn {
    internal const int LogLimit=16384, Pixels=640*448*2, MaxImage=Pixels+8192;
    internal const int Overhead=384+12+16;
    internal static byte[] Context(byte[] packet,string suffix){
        using(var hash=SHA256.Create())
            return hash.ComputeHash(Encoding.ASCII.GetBytes("JS24-private-v1/"+suffix+"/").Concat(packet).ToArray());
    }
    internal static byte[] Seal(byte[] modulus,byte[] context,byte[] plain){
        Compute.Require(modulus.Length==384&&context.Length==32&&plain.Length>0&&plain.Length<=MaxImage-Overhead);
        byte[] key=Cipher.Random(32),nonce=Cipher.Random(12),tag=new byte[16],cipher=new byte[plain.Length];
        try{
            Cipher.Gcm(true,key,nonce,context,plain,cipher,tag);
            using(var rsa=new RSACng())
            using(var output=new MemoryStream()){
                rsa.ImportParameters(new RSAParameters{Modulus=modulus,Exponent=new byte[]{1,0,1}});
                Compute.Write(output,rsa.Encrypt(key,RSAEncryptionPadding.OaepSHA256),nonce,cipher,tag);
                return output.ToArray();
            }
        }finally{Cipher.Zero(key);Cipher.Zero(cipher);}
    }
    internal static byte[] Open(RSACng key,byte[] context,byte[] envelope,int limit){
        Compute.Require(envelope.Length>Overhead&&envelope.Length<=limit);
        using(var input=new MemoryStream(envelope,false)){
            byte[] wrapped=Compute.Read(input,384),nonce=Compute.Read(input,12);
            byte[] cipher=Compute.Read(input,envelope.Length-Overhead),tag=Compute.Read(input,16);
            byte[] secret=key.Decrypt(wrapped,RSAEncryptionPadding.OaepSHA256),plain=new byte[cipher.Length];
            try{Cipher.Gcm(false,secret,nonce,context,cipher,plain,tag);return plain;}
            catch{Cipher.Zero(plain);throw;}
            finally{Cipher.Zero(secret);}
        }
    }
    internal static byte[] PackPixels(byte[] pixels){
        Compute.Require(pixels.Length==Pixels);
        using(var stream=new MemoryStream()){
            try{
                using(var zip=new DeflateStream(stream,CompressionLevel.Fastest,true))zip.Write(pixels,0,pixels.Length);
                return stream.ToArray();
            }finally{Cipher.Zero(stream.GetBuffer());}
        }
    }
    internal static byte[] PixelsFrom(byte[] encoded){
        using(var zip=new DeflateStream(new MemoryStream(encoded,false),CompressionMode.Decompress)){
            byte[] result=Compute.Read(zip,Pixels);
            try{Compute.Require(zip.ReadByte()==-1);return result;}
            catch{Cipher.Zero(result);throw;}
        }
    }
    internal static void PublishLog(byte[] packet,string text){
        string suffix="r"+Guid.NewGuid().ToString("N").Substring(0,12)+".jlg";
        var data=Encoding.UTF8.GetBytes(text);
        try{
            Compute.Require(data.Length<=LogLimit-Overhead);
            var body=Seal(packet.Skip(28).Take(384).ToArray(),Context(packet,suffix),data);
            FileLab.Publish(Path.Combine(FileLab.Root,Session.Stem(packet)+"."+suffix),body);
        }finally{Cipher.Zero(data);}
    }
    internal static void Receive(RSACng key,byte[] packet,string suffix){
        bool image=suffix=="render.jri";
        Compute.Require(image||System.Text.RegularExpressions.Regex.IsMatch(suffix,@"^r[0-9a-f]{12}\.jlg\z"));
        string stem=Session.Stem(packet);
        int cap=image?MaxImage:LogLimit;
        var envelope=FileLab.Read(Path.Combine(FileLab.Root,stem+"."+suffix),cap);
        var plain=Open(key,Context(packet,suffix),envelope,cap);
        byte[] pixels=null;
        try{
            if(image)pixels=PixelsFrom(plain);
            else{
                var text=new UTF8Encoding(false,true).GetString(plain);
                Compute.Require(text.StartsWith("JS24 ",StringComparison.Ordinal)&&
                    text.All(c=>c=='\r'||c=='\n'||!char.IsControl(c)));
            }
            var name=image?"render.u16":suffix+".txt";
            FileLab.AcceptOutput(Path.Combine(FileLab.Root,name),pixels??plain);
            Console.WriteLine("BOUND "+suffix+" request="+Session.Digest(packet)+" packet="+Session.Digest(envelope)+
                " plain="+Session.Digest(pixels??plain));
            Console.WriteLine("RECEIVED "+name+" bytes="+envelope.Length+" SHA256="+Session.Digest(envelope));
            Console.Out.Flush();
        }finally{Cipher.Zero(plain);Cipher.Zero(pixels);}
    }
}
