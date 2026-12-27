"""Check one borrowed forward pass against CPU PyTorch. Backward and SGD stay local."""
import argparse
from pathlib import Path
import struct
import torch

def sample():
    i = torch.arange(4608, dtype=torch.int64)
    return (((i * 37 + i // 7 + 11) % 23 - 11) / 8).float()

def export_input(path, x, weight):
    if tuple(x.shape) != (128,32) or tuple(weight.shape) != (32,16):
        raise ValueError("expected X[128,32] and W[32,16]")
    values = torch.cat([t.detach().cpu().float().flatten() for t in (x,weight)])
    if not values.isfinite().all() or values.abs().max()>1000:
        raise ValueError("input must be finite and in [-1000,1000]")
    with Path(path).open('xb') as out:
        out.write(struct.pack('<4608f', *values.tolist()))

def read(path, count):
    with Path(path).open("rb") as f:
        data = f.read(count*4+1)
    return torch.tensor(struct.unpack(f'<{count}f',data),dtype=torch.float32)

class Borrowed(torch.autograd.Function):
    @staticmethod
    def forward(ctx, x, weight, result):
        ctx.save_for_backward(x,weight,result)
        return result.clone()

    @staticmethod
    def backward(ctx, grad):
        x,w,y = ctx.saved_tensors
        dz = grad*(y>0)
        return dz@w.T, x.T@dz, None

def verify(data, result_path):
    x = data[:4096].reshape(128,32).requires_grad_(True)
    w = data[4096:].reshape(32,16).requires_grad_(True)
    y = read(result_path,2048).reshape(128,16)
    base = (x @ w).relu()
    torch.testing.assert_close(y,base,rtol=1e-5,atol=1e-4)
    loss = Borrowed.apply(x,w,y).square().mean()
    grad = torch.autograd.grad(loss, (x,w))
    ref = torch.autograd.grad(base.square().mean(), (x,w))
    for g,r in zip(grad,ref):
        torch.testing.assert_close(g,r,rtol=1e-5,atol=1e-4)
    with torch.no_grad():
        w.add_(grad[1],alpha=-0.01)
        after = (x@w).relu().square().mean()
    print(f"PASS 2048 outputs, dX and dW. Local SGD {loss.item():.7f} -> {after.item():.7f}")

if __name__=="__main__":
    parser=argparse.ArgumentParser()
    parser.add_argument('--export',type=Path)
    parser.add_argument('--input',type=Path)
    parser.add_argument('--result',type=Path)
    args=parser.parse_args()
    data=read(args.input,4608) if args.input else sample()
    if args.export:
        export_input(args.export,data[:4096].view(128,32),data[4096:].view(32,16))
    if args.result:
        verify(data,args.result)
    if not (args.export or args.result):
        parser.error("specify --export sample.jst or --result task.jsr")
