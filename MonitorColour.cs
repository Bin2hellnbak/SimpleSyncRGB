using System.Runtime.InteropServices;

namespace SimpleSyncRGB;

// Input is BGRA from the desktop. Output is the same packed RGB as the LED drivers.
sealed class DominantColour
{
    const int Bins=24;
    struct Band { public double Weight,Offset,Light,LightOffset; }
    int previous=-1;
    public int Pick(ReadOnlySpan<uint> pixels)
    {
        Span<Band> bands=stackalloc Band[Bins];
        bands.Clear();
        double energy=0;
        foreach(uint pixel in pixels) {
            int r=(int)(pixel>>16&255),g=(int)(pixel>>8&255),b=(int)(pixel&255);
            int v=Math.Max(r,Math.Max(g,b)),delta=v-Math.Min(r,Math.Min(g,b));
            // Scene brightness includes shadows and letterboxing. A tiny bright
            // icon on a black background must not light up the entire room.
            energy+=v;
            if(v<18 || delta<10 || delta*10<v) continue;
            double h=v==r ? (g-b)/(double)delta : v==g ? 2+(b-r)/(double)delta : 4+(r-g)/(double)delta;
            h=(h+6)*Bins/6;
            int bin=(int)Math.Round(h);
            double weight=Math.Sqrt(delta/255.0);
            ref var band=ref bands[bin%Bins];
            band.Weight+=weight;
            band.Offset+=weight*(h-bin);
            // Bright, colourful highlights carry more light than their dark surroundings.
            double light=Math.Max(0,v-24)*delta;
            band.Light+=light;
            band.LightOffset+=light*(h-bin);
        }
        double value=Math.Clamp((energy/Math.Max(1,pixels.Length)-6)*1.14,0,255);
        int high=(int)Math.Round(value);
        if(energy==0) {previous=-1;return 0;}
        if(high<3) high=0;
        double best=0;
        int winner=0;
        for(int i=0;i<Bins;i++) {
            double score=bands[i].Weight+.58*(bands[(i+Bins-1)%Bins].Weight+bands[(i+1)%Bins].Weight);
            // Keep the previous hue when near-equal regions exchange a few pixels.
            if(i==previous) score*=1.18;
            if(score>best){best=score;winner=i;}
        }
        bool coloured=best>=Math.Max(1,pixels.Length*.012);
        int normal=high*0x010101;
        if(coloured && high>0) {
            double sum=0,moment=0;
            for(int i=-1;i<=1;i++) {
                ref var band=ref bands[(winner+i+Bins)%Bins];
                sum+=band.Weight;
                moment+=band.Offset+i*band.Weight;
            }
            normal=Colour(high,winner+moment/sum,.9*Math.Min(1,best/Math.Max(1,pixels.Length*.055)));
            previous=winner;
        }

        // For dark scenes, gather related highlights over a wider hue range.
        // This keeps red embers and yellow flames together without averaging in
        // unrelated colours. Require several samples and cap the glow at 14%.
        const int limit=36;
        if(high>=limit || best==0) return normal;
        double support=0,lightSum=0,lightMoment=0;
        for(int i=-4;i<=4;i++) {
            ref var band=ref bands[(winner+i+Bins)%Bins];
            support+=band.Weight;
            lightSum+=band.Light;
            lightMoment+=band.LightOffset+i*band.Light;
        }
        if(lightSum==0) return normal;
        double confidence=Math.Clamp((support-3)/3,0,1);
        int glow=(int)Math.Round(confidence*Math.Min(limit,2.15*Math.Sqrt(lightSum/pixels.Length)));
        if(glow<3 || glow<=high) return normal;
        previous=winner;
        int highlight=Colour(glow,winner+lightMoment/lightSum,.92);
        // Add only the missing brightness, so the normal colour takes over smoothly.
        int Channel(int shift)=>((normal>>shift&255)+(int)Math.Round((highlight>>shift&255)*(glow-high)/(double)glow))<<shift;
        return Channel(0)|Channel(8)|Channel(16);
    }

    static int Colour(int high,double bin,double saturation)
    {
        double hue=((bin+Bins)%Bins)*6/Bins;
        int sector=(int)hue;
        int low=(int)Math.Round(high*(1-saturation));
        double fraction=hue-sector;
        int middle=low+(int)Math.Round((high-low)*(sector%2==0 ? fraction : 1-fraction));
        return sector switch {
            0=>high|middle<<8|low<<16,1=>middle|high<<8|low<<16,
            2=>low|high<<8|middle<<16,3=>low|middle<<8|high<<16,
            4=>middle|low<<8|high<<16,_=>high|low<<8|middle<<16
        };
    }
}

// Desktop Duplication on the primary output's adapter. Keep the large desktop
// surface on the GPU. Only a 24 x 14 sample grid crosses into system memory.
// The COM slots below use the Windows SDK dxgi1_2.h and d3d11.h interfaces.
sealed unsafe class PrimaryScreen : IDisposable
{
    const int Width=24,Height=14;
    const int NotFound=unchecked((int)0x887A0002),Timeout=unchecked((int)0x887A0027);
    readonly DominantColour picker=new();
    nint device,context,duplication,grid,monitor;
    bool held;
    [StructLayout(LayoutKind.Sequential)]
    struct OutputDesc {
        public fixed char Name[32];
        public int Left,Top,Right,Bottom,Attached,Rotation;
        public nint Monitor;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Texture {
        public uint W,H,Mips,ArraySize,Format,Samples,Quality,Usage,Bind,Cpu,Misc;
    }
    struct Box {public uint Left,Top,Front,Right,Bottom,Back;}
    struct Mapped {public nint Data;public uint Pitch,Depth;}
    [StructLayout(LayoutKind.Explicit,Size=48)]
    struct FrameInfo {
        [FieldOffset(0)] public long Present;
        [FieldOffset(24)] public int Protected;
    }
    [DllImport("user32.dll")] static extern nint MonitorFromPoint(long point,uint flags);
    [DllImport("dxgi.dll",ExactSpelling=true)] static extern int CreateDXGIFactory1(in Guid iid,out nint factory);
    [DllImport("d3d11.dll",ExactSpelling=true)] static extern int D3D11CreateDevice(nint adapter,int type,nint software,
        uint flags,nint levels,uint count,uint sdk,out nint device,nint selected,out nint context);
    static nint Slot(nint obj,int slot)=>(*(nint**)obj)[slot];
    static void Check(int hr) {if(hr<0) Marshal.ThrowExceptionForHR(hr);}
    static void Drop(ref nint obj){if(obj!=0){Marshal.Release(obj);obj=0;}}
    static nint Query(nint instance,Guid iid) {
        Check(Marshal.QueryInterface(instance,in iid,out nint value));
        return value;
    }
    public PrimaryScreen()
    {
        nint factory=0;
        try {
            monitor=MonitorFromPoint(0,1);
            Check(CreateDXGIFactory1(new Guid("770aae78-f26f-4dba-a829-253c83d1b387"),out factory));
            for(uint i=0;;i++) {
                nint adapter=0;
                int hr=((delegate* unmanaged[Stdcall]<nint,uint,nint*,int>)Slot(factory,12))(factory,i,&adapter);
                if(hr==NotFound) throw new IOException("No primary display");
                Check(hr);
                try {
                    for(uint j=0;;j++) {
                        nint output=0;
                        hr=((delegate* unmanaged[Stdcall]<nint,uint,nint*,int>)Slot(adapter,7))(adapter,j,&output);
                        if(hr==NotFound) break;
                        Check(hr);
                        try {
                            OutputDesc desc=default;
                            Check(((delegate* unmanaged[Stdcall]<nint,OutputDesc*,int>)Slot(output,7))(output,&desc));
                            if(desc.Attached==0 || desc.Monitor!=monitor) continue;
                            Open(adapter,output);
                            return;
                        } finally {Drop(ref output);}
                    }
                } finally {Drop(ref adapter);}
            }
        } catch {Dispose();throw;}
        finally {Drop(ref factory);}
    }

    void Open(nint adapter,nint output)
    {
        Check(D3D11CreateDevice(adapter,0,0,0,0,0,7,out device,0,out context));
        nint v1=Query(output,new Guid("00cddea8-939b-4b83-a340-a685226666cc"));
        try {
            nint dup=0;
            Check(((delegate* unmanaged[Stdcall]<nint,nint,nint*,int>)Slot(v1,22))(v1,device,&dup));
            duplication=dup;
        } finally {Drop(ref v1);}
        // BGRA8, staging usage, CPU read only.
        Texture desc=new(){W=Width,H=Height,Mips=1,ArraySize=1,Format=87,Samples=1,Usage=3,Cpu=0x20000};
        nint staging=0;
        Check(((delegate* unmanaged[Stdcall]<nint,Texture*,nint,nint*,int>)Slot(device,5))(device,&desc,0,&staging));
        grid=staging;
    }
    void ReleaseFrame()
    {
        if(!held) return;
        held=false;
        ((delegate* unmanaged[Stdcall]<nint,int>)Slot(duplication,14))(duplication);
    }
    public int? Read()
    {
        if(monitor!=MonitorFromPoint(0,1)) throw new IOException("Primary display changed");
        // Release just before acquiring to avoid redundant desktop copies.
        ReleaseFrame();
        FrameInfo info=default;
        nint resource=0;
        int hr=((delegate* unmanaged[Stdcall]<nint,uint,FrameInfo*,nint*,int>)Slot(duplication,8))(duplication,0,&info,&resource);
        if(hr==Timeout) return null;
        Check(hr);
        held=true;
        nint texture=0;
        try {
            if(info.Protected!=0) return 0;
            if(info.Present==0) return null; // cursor-only update
            texture=Query(resource,new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c"));
            Texture desc=default;
            ((delegate* unmanaged[Stdcall]<nint,Texture*,void>)Slot(texture,10))(texture,&desc);
            if(desc.Format!=87 || desc.W<Width || desc.H<Height) throw new IOException("Unexpected display format");
            var copy=(delegate* unmanaged[Stdcall]<nint,nint,uint,uint,uint,uint,nint,uint,Box*,void>)Slot(context,46);
            Box box=new(){Back=1};
            for(uint y=0;y<Height;y++) {
                box.Top=(2*y+1)*desc.H/(2*Height);
                box.Bottom=box.Top+1;
                for(uint x=0;x<Width;x++) {
                    box.Left=(2*x+1)*desc.W/(2*Width);
                    box.Right=box.Left+1;
                    copy(context,grid,0,x,y,0,texture,0,&box);
                }
            }
            Mapped mapped=default;
            Check(((delegate* unmanaged[Stdcall]<nint,nint,uint,uint,uint,Mapped*,int>)Slot(context,14))(context,grid,0,1,0,&mapped));
            Span<uint> samples=stackalloc uint[Width*Height];
            try {
                for(int y=0;y<Height;y++)
                    new ReadOnlySpan<uint>((byte*)mapped.Data+y*mapped.Pitch,Width).CopyTo(samples.Slice(y*Width,Width));
            } finally {((delegate* unmanaged[Stdcall]<nint,nint,uint,void>)Slot(context,15))(context,grid,0);}
            return picker.Pick(samples);
        } finally {Drop(ref texture);Drop(ref resource);}
    }
    public void Dispose()
    {
        ReleaseFrame();
        Drop(ref grid);Drop(ref duplication);Drop(ref context);Drop(ref device);
    }
}
