// Fixed Julia set, four subpixel samples. Q24 arithmetic is also verifiable on CPU.
// Only a small request-bound offset and a row number are parameters.
extern "C" __global__ void field(unsigned short *out, unsigned row, unsigned offset) {
    const int x = blockIdx.x * blockDim.x + threadIdx.x;
    const int y = row + blockIdx.y;
    if (x >= 640 || y >= 448) return;
    const long long one = 1LL << 24;
    unsigned s = 0;
    for (int k=0; k<4; ++k) {
        long long a = (4*x + 1 + 2*(k&1) - 1280)*22282LL + (int)(offset & 255)*53;
        long long b = (4*y + 1 + 2*(k>>1) - 896)*22282LL - (int)((offset>>8)&255)*53;
        for (int i=0; i<240; ++i) {
            long long aa=a*a, bb=b*b;
            if (aa+bb >= 4*one*one) break;
            b = ((2*a*b)>>24) + 2617246;
            a = ((aa-bb)>>24) - 13421773;
            ++s;
        }
    }
    out[y*640+x] = (unsigned short)s;
}
