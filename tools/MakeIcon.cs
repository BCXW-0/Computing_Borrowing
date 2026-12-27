using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;

// The executable and the in-app logo use the same paths. No download or runtime file needed.
internal static class MakeIcon {
    static void Main(string[] args){
        int[] sizes={16,20,24,32,40,48,64,128,256};
        using(var output=new BinaryWriter(File.Create(args[0]))){
            output.Write((ushort)0);output.Write((ushort)1);output.Write((ushort)sizes.Length);
            int offset=6+16*sizes.Length;
            foreach(int size in sizes){
                using(var image=new Bitmap(size,size,PixelFormat.Format32bppArgb))
                using(var g=Graphics.FromImage(image))
                using(var png=new MemoryStream()){
                    g.Clear(Color.Transparent);Look.Mark(g,0,0,size);
                    image.Save(png,ImageFormat.Png);
                    output.Write((byte)size);output.Write((byte)size);output.Write((ushort)0);
                    output.Write((ushort)1);output.Write((ushort)32);
                    output.Write((int)png.Length);output.Write(offset);
                    long header=output.BaseStream.Position;
                    output.BaseStream.Position=offset;output.Write(png.ToArray());
                    output.BaseStream.Position=header;offset+=(int)png.Length;
                }
            }
        }
    }
}
