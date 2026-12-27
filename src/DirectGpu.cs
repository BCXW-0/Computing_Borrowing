using System;
using System.Runtime.InteropServices;
static class DirectGpu{
    const int N=Compute.Input+Compute.Output;
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct Desc{[MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)]public string name;public uint vendor,device,sub,revision;public UIntPtr local,system,shared;public long luid; public uint flags;}
    [StructLayout(LayoutKind.Sequential)]struct BufferDesc{public uint bytes,usage,bind,cpu,misc,stride;}
    [StructLayout(LayoutKind.Sequential)]struct Mapped{public IntPtr data;public uint row,depth;}
    [DllImport("dxgi.dll")]static extern int CreateDXGIFactory1(ref Guid iid,out IntPtr f);
    [DllImport("d3d11.dll")]static extern int D3D11CreateDevice(IntPtr adapter,int type,IntPtr module,uint flags,IntPtr levels,uint n,uint sdk,out IntPtr dev,out uint fl,out IntPtr ctx);
    delegate int Enumerate(IntPtr p,uint i,out IntPtr a);
    delegate int Describe(IntPtr a,out Desc d);
    delegate int Create(IntPtr p,ref BufferDesc d,IntPtr init,out IntPtr b);
    delegate void Update(IntPtr c,IntPtr res,int sub,IntPtr box,IntPtr src,uint row,uint depth);
    delegate void Copy(IntPtr c,IntPtr dst,IntPtr src);
    delegate int Map(IntPtr c,IntPtr r,uint sub,uint type,uint flags,out Mapped m);
    delegate void Unmap(IntPtr c,IntPtr r,uint sub);
    delegate void State(IntPtr c);
    static T Method<T>(IntPtr obj,int i) where T:class{
        return (T)(object)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj),i*IntPtr.Size),typeof(T));
    }
    static void Check(int hr){if(hr<0)Marshal.ThrowExceptionForHR(hr);}
    static void Release(ref IntPtr p){if(p!=IntPtr.Zero){Marshal.Release(p);p=IntPtr.Zero;}}


    [DllImport("d3dcompiler_47.dll",CallingConvention=CallingConvention.StdCall)]
    static extern int D3DCompile(byte[] data,UIntPtr len,IntPtr name,IntPtr def,IntPtr include,
        string entry,string target,uint flags,uint flags2,out IntPtr code,out IntPtr errors);
    delegate IntPtr Pointer(IntPtr blob);
    delegate UIntPtr Size(IntPtr blob);
    delegate int View(IntPtr d,IntPtr resource,IntPtr desc,out IntPtr view);
    delegate int Shader(IntPtr d,IntPtr code,UIntPtr len,IntPtr link,out IntPtr shader);
    delegate void Bind(IntPtr c,uint slot,uint count,ref IntPtr view,IntPtr initial);
    delegate void SetShader(IntPtr c,IntPtr shader,IntPtr classes,uint count);
    delegate void Dispatch(IntPtr c,uint x,uint y,uint z);

    const string Hlsl=@"RWStructuredBuffer<float> buf:register(u0);
    [numthreads(64,1,1)]
    void main(uint3 id:SV_DispatchThreadID) {
      uint i=id.x; float v=0;
      for(uint k=0;k<32;k++) v+=buf[(i/16)*32+k]*buf[4096+k*16+(i%16)];
      buf[4608+i]=max(v,0.0f);
    }";
    static void Run(IntPtr a,byte[] input,byte[] output){
        IntPtr dev=IntPtr.Zero,ctx=IntPtr.Zero,res=IntPtr.Zero,read=IntPtr.Zero,code=IntPtr.Zero,errors=IntPtr.Zero,
            shader=IntPtr.Zero,view=IntPtr.Zero;
        byte[] data=new byte[N];
        GCHandle pin=GCHandle.Alloc(data,GCHandleType.Pinned);
        try{
            uint feature;
            Check(D3D11CreateDevice(a,0,IntPtr.Zero,0,IntPtr.Zero,0,7,out dev,out feature,out ctx));
            if(feature<0xb000)throw new NotSupportedException();
            byte[] src=System.Text.Encoding.ASCII.GetBytes(Hlsl);
            Check(D3DCompile(src,(UIntPtr)src.Length,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,"main","cs_5_0",0,0,out code,out errors));
            Check(Method<Shader>(dev,18)(dev,Method<Pointer>(code,3)(code),Method<Size>(code,4)(code),IntPtr.Zero,out shader));
            var desc=new BufferDesc{bytes=N,bind=0x80,misc=0x40,stride=4};
            Check(Method<Create>(dev,3)(dev,ref desc,IntPtr.Zero,out res));
            Check(Method<View>(dev,8)(dev,res,IntPtr.Zero,out view));
            desc=new BufferDesc{bytes=N,usage=3,cpu=0x20000};
            Check(Method<Create>(dev,3)(dev,ref desc,IntPtr.Zero,out read));
            Buffer.BlockCopy(input,0,data,0,input.Length);
            try{
                // Four X rows per dispatch. Preserve the weights at their original
                // offset and reuse the first four rows and first 64 result slots.
                using(var pace=GpuPacing.Open()){
                    for(int tile=0;tile<GpuPacing.Batches;tile++){
                        pace.Before(tile);
                        int bytes=GpuPacing.Rows*GpuPacing.RowBytes;
                        Buffer.BlockCopy(input,tile*bytes,data,0,bytes);
                        Method<Update>(ctx,48)(ctx,res,0,IntPtr.Zero,pin.AddrOfPinnedObject(),0,0);
                        Method<Bind>(ctx,68)(ctx,0,1,ref view,IntPtr.Zero);
                        Method<SetShader>(ctx,69)(ctx,shader,IntPtr.Zero,0);
                        Method<Dispatch>(ctx,41)(ctx,1,1,1);
                        Method<State>(ctx,110)(ctx);
                        ReadBack(ctx,res,read,data);
                        Buffer.BlockCopy(data,input.Length,output,tile*GpuPacing.TileBytes,GpuPacing.TileBytes);
                    }
                }
            }finally{
                Method<State>(ctx,110)(ctx);
                Cipher.Zero(data);
                Method<Update>(ctx,48)(ctx,res,0,IntPtr.Zero,pin.AddrOfPinnedObject(),0,0);
                ReadBack(ctx,res,read,data);
                for(int i=0;i<N;i++)if(data[i]!=0)throw new InvalidOperationException("GPU 清零未确认。");
            }
        }finally{
            Cipher.Zero(data);pin.Free();
            Release(ref view);Release(ref shader);Release(ref code);Release(ref errors);Release(ref read);Release(ref res);
            if(ctx!=IntPtr.Zero){Method<State>(ctx,110)(ctx);Method<State>(ctx,111)(ctx);}
            Release(ref ctx);Release(ref dev);
        }
    }
    static void ReadBack(IntPtr ctx,IntPtr res,IntPtr read,byte[] data){
        Method<Copy>(ctx,47)(ctx,read,res);
        Mapped m;Check(Method<Map>(ctx,14)(ctx,read,0,1,0,out m));
        try{Marshal.Copy(m.data,data,0,N);}finally{Method<Unmap>(ctx,15)(ctx,read,0);}
    }
    public static void ComputeOn(byte[] input,byte[] output,int backend){
        IntPtr f=IntPtr.Zero,a=IntPtr.Zero;
        try{
            Guid id=new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
            Check(CreateDXGIFactory1(ref id,out f));
            for(uint i=0;i<48;i++){
                int hr=Method<Enumerate>(f,12)(f,i,out a);if((uint)hr==0x887A0002u)break;Check(hr);
                try{
                    Desc d;Check(Method<Describe>(a,10)(a,out d));
                    if((d.flags&3)!=0)continue;
                    if(backend==1 && d.vendor!=0x1002 && d.vendor!=0x8086)continue;
                    if(backend==2 && d.vendor!=0x10de)continue;
                    Run(a,input,output);return;
                }finally{Release(ref a);}
            }
            throw new NotSupportedException();
        }finally{Release(ref f);}
    }
}
