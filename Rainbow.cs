namespace SimpleSyncRGB
{
    // Shared by the tray and the .NET Framework Aura host. One turn is six RGB ramps.
    internal static class Rainbow
    {
        internal const int Turn=1536;
        // Saturate channels independently to contain rounding at full brightness.
        internal static int Overlay(int rgb,int phase,int level)
        {
            if(level==0) return rgb;
            int wave=Color(phase,level);
            if(rgb==0) return wave;
            int result=0;
            for(int shift=0;shift<=16;shift+=8)
                result|=System.Math.Min(255,((rgb>>shift)&255)+((wave>>shift)&255))<<shift;
            return result;
        }
        internal static int Color(int phase,int level)
        {
            int h=(phase%Turn+Turn)%Turn;
            int peak=(255*level+50)/100;
            int up=((h%256)*level+50)/100, down=peak-up;
            switch(h/256) {
                case 0:return peak | up<<8;
                case 1:return down | peak<<8;
                case 2:return peak<<8 | up<<16;
                case 3:return down<<8 | peak<<16;
                case 4:return up | peak<<16;
                default:return peak | down<<16;
            }
        }
    }
}
