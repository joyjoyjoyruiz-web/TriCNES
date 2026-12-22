using System;
using System.Runtime.InteropServices.JavaScript;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using TriCNES;

namespace System.Drawing
{
    public struct Color
    {
        private readonly int _argb;
        private Color(int argb) => _argb = argb;
        public int ToArgb() => _argb;
        public static Color FromArgb(int argb) => new Color(argb);
        public static Color FromArgb(int r, int g, int b) =>
            new Color(unchecked((int)(0xFF000000 | ((uint)(byte)r << 16) | ((uint)(byte)g << 8) | (uint)(byte)b)));
    }

    public class Bitmap : IDisposable
    {
        public Bitmap(int w, int h, int stride, Imaging.PixelFormat fmt, IntPtr ptr) { }
        public void Dispose() { }
    }
}

namespace System.Drawing.Imaging
{
    public enum PixelFormat { Format32bppPArgb }
}

public partial class Program
{
    private static Emulator emu;
    private static byte[] rgbaBuffer = new byte[256 * 240 * 4];
    private static float[] audioBuffer = new float[735];
    private static double p1Phase, p2Phase, triPhase;
    private static ushort noiseLfsr = 1;
    private static readonly byte[] DutyTable = { 0b00000001, 0b00000011, 0b00001111, 0b11111100 };
    private static readonly byte[] TriSeq = { 15,14,13,12,11,10,9,8,7,6,5,4,3,2,1,0,0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15 };
    private static readonly ushort[] NoisePeriodLUT = { 4,8,16,32,64,96,128,160,202,254,380,508,762,1016,2034,4068 };

    public static async Task Main(string[] args)
    {
        var builder = WebAssemblyHostBuilder.CreateDefault(args);
        await builder.Build().RunAsync();
    }

    [JSExport]
    public static bool LoadRom(byte[] romBytes)
    {
        try
        {
            emu = new Emulator();
            var cart = new Cartridge(romBytes);
            cart.Emu = emu;
            emu.Cart = cart;
            emu.Reset();
            return true;
        }
        catch
        {
            return false;
        }
    }

    [JSExport]
    public static void SetController(int mask)
    {
        if (emu != null) emu.ControllerPort1 = (byte)mask;
    }

    [JSExport]
    public static void ResetEmu()
    {
        emu?.ResetButton();
    }

    [JSExport]
    public static byte[] StepFrame()
    {
        if (emu == null) return rgbaBuffer;
        emu._CoreFrameAdvance();
        int[] bits = emu.Screen.Bits;
        for (int i = 0; i < bits.Length; i++)
        {
            uint argb = unchecked((uint)bits[i]);
            int idx = i * 4;
            rgbaBuffer[idx + 0] = (byte)(argb >> 16);
            rgbaBuffer[idx + 1] = (byte)(argb >> 8);
            rgbaBuffer[idx + 2] = (byte)(argb);
            rgbaBuffer[idx + 3] = 255;
        }
        SynthesizeAudio();
        return rgbaBuffer;
    }

    [JSExport]
    public static float[] GetAudioSamples() => audioBuffer;

    private static void SynthesizeAudio()
    {
        const double cpuHz = 1789773.0;
        const double sampleRate = 44100.0;
        int p1Timer = ((emu.APU_Register[3] & 7) << 8) | emu.APU_Register[2];
        int p2Timer = ((emu.APU_Register[7] & 7) << 8) | emu.APU_Register[6];
        int triTimer = ((emu.APU_Register[0xB] & 7) << 8) | emu.APU_Register[0xA];
        int p1Duty = (emu.APU_Register[0] >> 6) & 3;
        int p2Duty = (emu.APU_Register[4] >> 6) & 3;
        float p1Vol = (emu.APU_Status_Pulse1 && emu.APU_LengthCounter_Pulse1 > 0 && p1Timer >= 8) ? (emu.APU_Register[0] & 0x0F) / 15f : 0f;
        float p2Vol = (emu.APU_Status_Pulse2 && emu.APU_LengthCounter_Pulse2 > 0 && p2Timer >= 8) ? (emu.APU_Register[4] & 0x0F) / 15f : 0f;
        bool triOn = emu.APU_Status_Triangle && emu.APU_LengthCounter_Triangle > 0 && triTimer >= 2;
        float noiseVol = (emu.APU_Status_Noise && emu.APU_LengthCounter_Noise > 0) ? (emu.APU_Register[0xC] & 0x0F) / 15f : 0f;
        int noisePeriod = NoisePeriodLUT[emu.APU_Register[0xE] & 0x0F];
        bool noiseMode = (emu.APU_Register[0xE] & 0x80) != 0;
        double noiseTimer = 0;

        for (int i = 0; i < audioBuffer.Length; i++)
        {
            float p1 = 0f, p2 = 0f, tri = 0f, noise = 0f;
            if (p1Vol > 0f)
            {
                p1Phase = (p1Phase + (cpuHz / (16.0 * (p1Timer + 1))) / sampleRate) % 1.0;
                int step = (int)(p1Phase * 8.0) & 7;
                p1 = ((DutyTable[p1Duty] >> step) & 1) != 0 ? p1Vol : -p1Vol;
            }
            if (p2Vol > 0f)
            {
                p2Phase = (p2Phase + (cpuHz / (16.0 * (p2Timer + 1))) / sampleRate) % 1.0;
                int step = (int)(p2Phase * 8.0) & 7;
                p2 = ((DutyTable[p2Duty] >> step) & 1) != 0 ? p2Vol : -p2Vol;
            }
            if (triOn)
            {
                triPhase = (triPhase + (cpuHz / (32.0 * (triTimer + 1))) / sampleRate) % 1.0;
                tri = (TriSeq[(int)(triPhase * 32.0) & 31] - 7.5f) / 7.5f;
            }
            if (noiseVol > 0f)
            {
                noiseTimer += cpuHz / sampleRate;
                while (noiseTimer >= noisePeriod)
                {
                    noiseTimer -= noisePeriod;
                    int tap = noiseMode ? 6 : 1;
                    int fb = ((noiseLfsr & 1) ^ ((noiseLfsr >> tap) & 1));
                    noiseLfsr = (ushort)((noiseLfsr >> 1) | (fb << 14));
                }
                noise = (noiseLfsr & 1) == 0 ? noiseVol : -noiseVol;
            }
            float dmc = (emu.APU_DMC_Output - 64) / 64f;
            audioBuffer[i] = 0.14f * (p1 + p2) + 0.16f * tri + 0.10f * noise + 0.12f * dmc;
        }
    }
}
