// Only built-in code may run on the lender's GPU. Layout in docs/通信与计算规范.md.
extern "C" __global__ void layer(float *buffer) {
    unsigned i=blockIdx.x*blockDim.x+threadIdx.x;
    if(i>=2048) return;
    float value=0.0f;
    for(unsigned k=0;k<32;k++)
        value+=buffer[(i/16)*32+k]*buffer[4096+k*16+(i%16)];
    buffer[4608+i]=value>0?value:0;
}
