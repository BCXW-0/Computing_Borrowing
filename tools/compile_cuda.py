"""Optional offline rebuild: NVIDIA CUDA 13.0 NVRTC + nvJitLink. Does not require a GPU context."""
from pathlib import Path
import os, sys, ctypes as c
base=Path(__file__).resolve().parents[1]
folder=Path(sys.argv[1]).resolve()
ctx=os.add_dll_directory(str(folder))
os.environ["PATH"]=str(folder)+os.pathsep+os.environ["PATH"]
builtins=c.CDLL(str(folder/"nvrtc-builtins64_130.dll"))
rtc=c.CDLL(str(folder/'nvrtc64_130_0.dll'))
link=c.CDLL(str(folder/'nvJitLink_130_0.dll'))
def ok(rc):
    if rc: raise RuntimeError(f'CUDA compiler code {rc}')
p=c.c_void_p()
src=(base/'src/layer.cu').read_text(encoding='utf-8-sig').encode('utf8')
ok(rtc.nvrtcCreateProgram(c.byref(p),src,b'layer.cu',0,None,None))
try:
    cmd=(c.c_char_p*2)(b'--gpu-architecture=compute_75',b'--fmad=false')
    rc=rtc.nvrtcCompileProgram(p,len(cmd),cmd)
    if rc:
        n=c.c_size_t();rtc.nvrtcGetProgramLogSize(p,c.byref(n))
        msg=c.create_string_buffer(n.value);rtc.nvrtcGetProgramLog(p,msg);print(msg.value.decode())
    ok(rc)
    n=c.c_size_t()
    ok(rtc.nvrtcGetPTXSize(p,c.byref(n)))
    data=c.create_string_buffer(n.value);ok(rtc.nvrtcGetPTX(p,data))
finally:
    ok(rtc.nvrtcDestroyProgram(c.byref(p)))
j=c.c_void_p()
opts=(c.c_char_p*1)(b'-arch=sm_89')
ok(link.nvJitLinkCreate(c.byref(j),1,opts))
try:
    ok(link.nvJitLinkAddData(j,2,data,n,b'layer.ptx')) # NVJITLINK_INPUT_PTX
    ok(link.nvJitLinkComplete(j))
    size=c.c_size_t()
    ok(link.nvJitLinkGetLinkedCubinSize(j,c.byref(size)))
    print('Offline sm_89 cubin bytes:',size.value)
finally:
    ok(link.nvJitLinkDestroy(c.byref(j)))
(base/'src/layer.ptx').write_bytes(data.value)
print('Embedded PTX bytes:',len(data.value))
