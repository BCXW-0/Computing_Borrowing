using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Text;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;

static class Cipher {
    // Windows bcrypt.h BCRYPT_AUTHENTICATED_CIPHER_MODE_INFO, x64.
    [StructLayout(LayoutKind.Sequential)]
    struct Info {
        public int size,version;
        public IntPtr nonce; public int n;
        public IntPtr aad; public int a;
        public IntPtr tag; public int t;
        public IntPtr mac; public int m,cbAAD;
        public long cbData; public int flags;
    }
    const string Lib="bcrypt.dll";
    [DllImport(Lib,CharSet=CharSet.Unicode)] static extern int BCryptOpenAlgorithmProvider(out IntPtr h,string id,string provider,int flags);
    [DllImport(Lib,CharSet=CharSet.Unicode)] static extern int BCryptSetProperty(IntPtr h,string prop,byte[] val,int size,int flags);
    [DllImport(Lib)] static extern int BCryptGenerateSymmetricKey(IntPtr h,out IntPtr key,IntPtr obj,int len,byte[] secret,int size,int flags);
    [DllImport(Lib)] static extern int BCryptEncrypt(IntPtr key,byte[] src,int sl,ref Info info,IntPtr iv,int il,[Out]byte[] dst,int dl,out int n,int flags);
    [DllImport(Lib)] static extern int BCryptDecrypt(IntPtr key,byte[] src,int sl,ref Info info,IntPtr iv,int il,[Out]byte[] dst,int dl,out int n,int flags);
    [DllImport(Lib)] static extern int BCryptDestroyKey(IntPtr k);
    [DllImport(Lib)] static extern int BCryptCloseAlgorithmProvider(IntPtr h,int flags);
    static void Ok(int status){ if(status!=0)throw new CryptographicException(status); }
    public static void Zero(byte[] b){
        if(b==null)return;
        for(int i=0;i<b.Length;i++)Volatile.Write(ref b[i],(byte)0);
        for(int i=0;i<b.Length;i++)if(Volatile.Read(ref b[i])!=0)throw new Exception("zero check");
    }
    public static byte[] Random(int n){byte[] x=new byte[n];using(var rng=RandomNumberGenerator.Create())rng.GetBytes(x);return x;}
    public static void Gcm(bool encrypt,byte[] secret,byte[] nonce,byte[] aad,byte[] src,byte[] dst,byte[] tag){
        if(nonce.Length!=12||secret.Length!=32||tag.Length!=16||src.Length!=dst.Length)throw new ArgumentException();
        IntPtr h=IntPtr.Zero,key=IntPtr.Zero;
        var pins=new GCHandle[3];
        try {
            Ok(BCryptOpenAlgorithmProvider(out h,"AES",null,0));
            byte[] mode=Encoding.Unicode.GetBytes("ChainingModeGCM\0");
            Ok(BCryptSetProperty(h,"ChainingMode",mode,mode.Length,0));
            Ok(BCryptGenerateSymmetricKey(h,out key,IntPtr.Zero,0,secret,secret.Length,0));
            pins[0]=GCHandle.Alloc(nonce,GCHandleType.Pinned);
            pins[1]=GCHandle.Alloc(aad,GCHandleType.Pinned);
            pins[2]=GCHandle.Alloc(tag,GCHandleType.Pinned);
            var i=new Info {size=Marshal.SizeOf(typeof(Info)),version=1,nonce=pins[0].AddrOfPinnedObject(),n=nonce.Length,
                aad=pins[1].AddrOfPinnedObject(),a=aad.Length,tag=pins[2].AddrOfPinnedObject(),t=tag.Length};
            int n;
            int code=encrypt?BCryptEncrypt(key,src,src.Length,ref i,IntPtr.Zero,0,dst,dst.Length,out n,0):
                BCryptDecrypt(key,src,src.Length,ref i,IntPtr.Zero,0,dst,dst.Length,out n,0);
            if(code!=0||n!=dst.Length){Zero(dst);Ok(code);throw new InvalidDataException();}
        } finally {
            foreach(var pin in pins)if(pin.IsAllocated)pin.Free();
            int k=key!=IntPtr.Zero?BCryptDestroyKey(key):0;
            int a=h!=IntPtr.Zero?BCryptCloseAlgorithmProvider(h,0):0;
            Ok(k);Ok(a);
        }
    }
}
