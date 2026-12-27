using System;
using System.Reflection;
using System.Runtime.InteropServices;

static class CudaGpu {
    const string Dll="nvcuda.dll";
    [DllImport(Dll)]static extern int cuInit(int flags);
    [DllImport(Dll)]static extern int cuDeviceGet(out int d,int ordinal);
    [DllImport(Dll)]static extern int cuCtxCreate_v2(out IntPtr ctx,int flags,int d);
    [DllImport(Dll)]static extern int cuCtxDestroy_v2(IntPtr ctx);
    [DllImport(Dll)]static extern int cuCtxSynchronize();
    [DllImport(Dll)]static extern int cuModuleLoadData(out IntPtr m,byte[] image);
    [DllImport(Dll)]static extern int cuModuleGetFunction(out IntPtr fn,IntPtr m,string name);
    [DllImport(Dll)]static extern int cuModuleUnload(IntPtr m);
    [DllImport(Dll)]static extern int cuMemAlloc_v2(out ulong p,UIntPtr size);
    [DllImport(Dll)]static extern int cuMemFree_v2(ulong p);
    [DllImport(Dll)]static extern int cuMemsetD8_v2(ulong p,byte v,UIntPtr count);
    [DllImport(Dll)]static extern int cuMemcpyHtoD_v2(ulong p,byte[] a,UIntPtr size);
    [DllImport(Dll)]static extern int cuMemcpyDtoH_v2([Out]byte[] a,ulong p,UIntPtr size);
    [DllImport(Dll)]static extern int cuLaunchKernel(IntPtr fn,uint gx,uint gy,uint gz,uint bx,uint by,uint bz,uint shared,IntPtr stream,IntPtr[] args,IntPtr extra);
    static void Ok(int code){if(code!=0)throw new InvalidOperationException("CUDA status "+code);}
    internal static void Execute(byte[] input,byte[] output){
        IntPtr ctx=IntPtr.Zero,m=IntPtr.Zero,fn,arg=IntPtr.Zero;
        ulong p=0;int device;
        var zeros=new byte[input.Length+output.Length];
        UIntPtr size=(UIntPtr)zeros.Length;
        Ok(cuInit(0));Ok(cuDeviceGet(out device,0));Ok(cuCtxCreate_v2(out ctx,4,device));
        try{
            using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("layer.ptx")){
                byte[] asm=new byte[stream.Length+1];
                Compute.Require(stream.Read(asm,0,(int)stream.Length)==stream.Length);
                Ok(cuModuleLoadData(out m,asm));
            }
            Ok(cuModuleGetFunction(out fn,m,"layer"));
            Ok(cuMemAlloc_v2(out p,size));
            arg=Marshal.AllocHGlobal(8);Marshal.WriteInt64(arg,(long)p);
            Ok(cuMemcpyHtoD_v2(p,input,(UIntPtr)input.Length));
            Ok(cuLaunchKernel(fn,32,1,1,64,1,1,0,IntPtr.Zero,new[]{arg},IntPtr.Zero));
            Ok(cuCtxSynchronize());
            Ok(cuMemcpyDtoH_v2(output,p+(ulong)input.Length,(UIntPtr)output.Length));
        }finally{
            try{
                if(p!=0){
                    Ok(cuCtxSynchronize());Ok(cuMemsetD8_v2(p,0,size));Ok(cuCtxSynchronize());
                    Ok(cuMemcpyDtoH_v2(zeros,p,size));foreach(byte b in zeros)Compute.Require(b==0);
                }
            }finally{
                Cipher.Zero(zeros);
                if(arg!=IntPtr.Zero)Marshal.FreeHGlobal(arg);
                int free=p==0?0:cuMemFree_v2(p);
                int unload=m==IntPtr.Zero?0:cuModuleUnload(m);
                int destroy=cuCtxDestroy_v2(ctx);
                Ok(free);Ok(unload);Ok(destroy);
            }
        }
    }
}
