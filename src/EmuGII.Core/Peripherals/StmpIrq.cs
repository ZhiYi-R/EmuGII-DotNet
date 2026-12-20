namespace EmuGII.Core.Peripherals;

/// <summary>
/// STMP3770 ICOLL interrupt vector numbers (matching ExistOS hw_irq.h and Datasheet Ch.5).
/// </summary>
public static class StmpIrq
{
    public const int DebugUart = 0;
    public const int Vdd5v = 3;
    public const int DacDma = 5;
    public const int DacError = 6;
    public const int UsbCtrl = 11;
    public const int UsbWakeup = 12;
    public const int GpmiDma = 13;
    public const int Ssp1Dma = 14;
    public const int Gpio0 = 16;
    public const int Gpio1 = 17;
    public const int Gpio2 = 18;
    public const int Ecc8 = 21;
    public const int RtcAlarm = 22;
    public const int Timer0 = 28;
    public const int Timer1 = 29;
    public const int Timer2 = 30;
    public const int Timer3 = 31;
    public const int BattBrownout = 32;
    public const int VdddBrownout = 33;
    public const int VddioBrownout = 34;
    public const int Vdd18Brownout = 35;
    public const int LradcCh0 = 37;
    public const int LradcCh7 = 44;
    public const int LcdifDma = 45;
    public const int LcdifError = 46;
    public const int Rtc1Ms = 48;
    public const int Gpmi = 51;
    public const int DcpVmi = 53;
    public const int Dcp = 54;
    public const int PowerMisc63 = 63;
    public const int Vdd5vDroop = 64;
}
