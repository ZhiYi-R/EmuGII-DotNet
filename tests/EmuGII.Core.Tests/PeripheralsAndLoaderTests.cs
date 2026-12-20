using System.Buffers.Binary;
using System.Security.Cryptography;
using EmuGII.Core;
using EmuGII.Core.Devices;
using EmuGII.Core.Loader;
using EmuGII.Core.Memory;
using EmuGII.Core.Peripherals;

namespace EmuGII.Core.Tests;

public class PeripheralsAndLoaderTests
{
    [Fact]
    public void KeypadMatrix_ScansRowsColsAndOnKey()
    {
        var kp = new PinctrlKeypadController();
        kp.Write32(0x008u, 0xC000_0000u); // Clear SFTRST & CLKGATE

        // Configure Bank 1 columns (pins 22,23,25,26,27) as inputs (DOE=0)
        // Drive Row 1 (Bank 2, Pin 5) LOW: DOE[2] bit 5 = 1, DOUT[2] bit 5 = 0
        kp.Write32(0x624u, 1u << 5); // DOE2 SET bit 5
        kp.Write32(0x428u, 1u << 5); // DOUT2 CLR bit 5

        // Initially no key pressed -> all column pins read HIGH
        uint dinIdle = kp.Read32(0x510u);
        Assert.NotEqual(0u, dinIdle & (1u << 25)); // Col 1 (Pin 25) is HIGH

        // Press F2 = (Row 1, Col 1) -> Bank 1 Pin 25 must pull LOW
        kp.SetKey(Hp39Key.F2, true);
        uint dinPressed = kp.Read32(0x510u);
        Assert.Equal(0u, dinPressed & (1u << 25));
        Assert.NotEqual(0u, dinPressed & (1u << 23)); // Col 0 still HIGH

        // Release F2 -> Col 1 returns HIGH
        kp.SetKey(Hp39Key.F2, false);
        Assert.NotEqual(0u, kp.Read32(0x510u) & (1u << 25));

        // ON/C key -> Bank 0 Pin 14 active HIGH
        Assert.Equal(0u, kp.Read32(0x500u) & (1u << 14));
        kp.SetKey(Hp39Key.On, true);
        Assert.NotEqual(0u, kp.Read32(0x500u) & (1u << 14));
    }

    [Fact]
    public void St7586sDisplay_IdPixelsInversionAndAnnunciators()
    {
        var lcd = new St7586sDisplay();
        lcd.WriteCommand(0xDA); Assert.Equal(0x75, lcd.ReadDataByte());
        lcd.WriteCommand(0xDB); Assert.Equal(0x86, lcd.ReadDataByte());
        lcd.WriteCommand(0xDC); Assert.Equal(0x01, lcd.ReadDataByte());

        lcd.WriteCommand(0x29); // Display ON
        lcd.WriteCommand(0x21); // Display Inverse ON (ExistOS convention: 0x00=ink, 0xFF=bg)
        lcd.WriteCommand(0x25); lcd.WriteData([60]);
        Assert.True(lcd.DisplayOn);
        Assert.True(lcd.Inverted);
        Assert.Equal(60, lcd.Contrast);

        // Write 3 pixels at col=0 (x=0..2), row=8 (active y=0)
        lcd.WriteCommand(0x2A); lcd.WriteData([0, 0, 0, 0]);
        lcd.WriteCommand(0x2B); lcd.WriteData([0, 8, 0, 8]);
        lcd.WriteCommand(0x2C); lcd.WriteData([0x00, 0x80, 0xFF]);

        byte[] fb = new byte[St7586sDisplay.ScreenWidth * St7586sDisplay.ScreenHeight];
        lcd.CopyFramebufferGrayscale(fb);
        Assert.Equal(0x00, fb[0]);
        Assert.Equal(0x80, fb[1]);
        Assert.Equal(0xFF, fb[2]);

        // Write indicator strip (sx=0, ex=86, sy=0, ey=24) with BatteryBox(84) + Busy(82) + LeftShift(37)
        byte[] ind = new byte[87];
        Array.Fill(ind, (byte)0xFF);
        ind[84] = 0x00;
        ind[82] = 0x00;
        ind[37] = 0x00;
        lcd.WriteCommand(0x2A); lcd.WriteData([0, 0, 0, 86]);
        lcd.WriteCommand(0x2B); lcd.WriteData([0, 0, 0, 24]);
        lcd.WriteCommand(0x2C); lcd.WriteData(ind);

        Assert.True(lcd.Annunciators.HasFlag(Hp39Annunciators.BatteryBox));
        Assert.True(lcd.Annunciators.HasFlag(Hp39Annunciators.Busy));
        Assert.True(lcd.Annunciators.HasFlag(Hp39Annunciators.LeftShift));
        Assert.False(lcd.Annunciators.HasFlag(Hp39Annunciators.Tx));
    }

    [Fact]
    public void VirtualNandFlash_WriteReadEraseAndPersistenceRoundTrip()
    {
        var nand = new VirtualNandFlash();
        byte[] payload = new byte[5000];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 37 + 13);

        uint startPage = 100u * VirtualNandFlash.PagesPerBlock;
        nand.WriteImagePages(startPage, payload, writeStmpMeta: true);
        Assert.False(nand.IsPageErased(startPage));

        byte[] readBack = new byte[VirtualNandFlash.PageDataSize];
        byte[] spare = new byte[VirtualNandFlash.PageSpareSize];
        nand.ReadPageDirect(startPage, readBack, spare);
        Assert.Equal(payload[..VirtualNandFlash.PageDataSize], readBack);
        Assert.Equal((byte)'S', spare[2]);
        Assert.Equal((byte)'T', spare[3]);
        Assert.Equal((byte)'M', spare[4]);
        Assert.Equal((byte)'P', spare[5]);

        // Persist and reload from temp file
        string tmp = Path.Combine(Path.GetTempPath(), $"emugii_test_{Guid.NewGuid():N}.nand");
        try
        {
            nand.SaveToFile(tmp);
            var nand2 = new VirtualNandFlash();
            nand2.LoadFromFile(tmp);

            byte[] readBack2 = new byte[VirtualNandFlash.PageDataSize];
            nand2.ReadPageDirect(startPage, readBack2, spare);
            Assert.Equal(readBack, readBack2);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public void DcpController_Aes128CbcAndSha1WorkPacket()
    {
        using var bus = new MemoryBus();
        var icoll = new IcollController();
        var dcp = new DcpController(bus, icoll);

        dcp.Write32(0x008u, 0xC000_0000u); // Unreset & ungate
        dcp.Write32(0x024u, 0x0000_0001u); // Enable Channel 0

        byte[] plain = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
        byte[] iv = [0xAA, 0xBB, 0xCC, 0xDD, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0x00, 0xFE, 0xDC];
        byte[] expectedCipher;
        using (var aes = Aes.Create())
        {
            aes.Key = new byte[16]; // All-zero OTP key
            aes.IV = iv;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.None;
            expectedCipher = aes.CreateEncryptor().TransformFinalBlock(plain, 0, plain.Length);
        }

        const uint pktAddr = 0x1000u;
        const uint srcAddr = 0x1100u;
        const uint dstAddr = 0x1200u;
        const uint payAddr = 0x1300u;

        bus.DmaWriteBytes(srcAddr, plain);
        bus.DmaWriteBytes(payAddr, iv);

        // Work packet: DECR_SEMAPHORE(1) | ENABLE_CIPHER(5) | CIPHER_ENCRYPT(8) | CIPHER_INIT(9) | OTP_KEY(10)
        uint ctrl0 = (1u << 1) | (1u << 5) | (1u << 8) | (1u << 9) | (1u << 10);
        uint ctrl1 = (1u << 4); // CIPHER_MODE = CBC (1)
        bus.DmaWrite32(pktAddr + 0x00u, 0u);
        bus.DmaWrite32(pktAddr + 0x04u, ctrl0);
        bus.DmaWrite32(pktAddr + 0x08u, ctrl1);
        bus.DmaWrite32(pktAddr + 0x0Cu, srcAddr);
        bus.DmaWrite32(pktAddr + 0x10u, dstAddr);
        bus.DmaWrite32(pktAddr + 0x14u, 16u);
        bus.DmaWrite32(pktAddr + 0x18u, payAddr);

        dcp.Write32(0x100u, pktAddr); // CH0CMDPTR
        dcp.Write32(0x110u, 1u);      // CH0SEMA += 1 (triggers execution)

        byte[] actualCipher = new byte[16];
        bus.DmaReadBytes(dstAddr, actualCipher);
        Assert.Equal(expectedCipher, actualCipher);
        Assert.Equal(1u, bus.DmaRead32(pktAddr + 0x1Cu) & 1u); // COMPLETE bit set
    }

    [Fact]
    public void FirmwareLoader_ZeroKeySbRoundTripMatchesElfPayload()
    {
        // Construct a minimal valid ARM32 little-endian ELF loading 32 bytes at paddr 0x0000_0000 with entry 0x10
        byte[] elf = new byte[128];
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(0), 0x464C457Fu); // \x7FELF
        elf[4] = 1; // 32-bit
        elf[5] = 1; // little-endian
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(24), 0x0000_0010u); // entry
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(28), 52u);          // e_phoff
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(42), 32);           // e_phentsize
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(44), 1);            // e_phnum

        // Program header at offset 52
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(52), 1u);  // PT_LOAD
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(56), 96u); // p_offset
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(60), 0u);  // p_vaddr
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(64), 0u);  // p_paddr
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(68), 32u); // p_filesz
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(72), 32u); // p_memsz

        for (int i = 0; i < 32; i++) elf[96 + i] = (byte)(0xA0 + i);

        byte[] sb = FirmwareLoader.BuildUnencryptedSbFromElf(elf);
        Assert.True(FirmwareLoader.IsSbImage(sb));
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(sb.AsSpan(40))); // nr_keys=1 (elftosb -z)

        using var bus = new MemoryBus();
        uint entry = FirmwareLoader.LoadSbToBus(sb, bus);
        Assert.Equal(0x0000_0010u, entry);

        byte[] loaded = new byte[32];
        bus.DmaReadBytes(0u, loaded);
        Assert.Equal(elf[96..128], loaded);
    }

    [Fact]
    public void PowerController_BrownoutInjectionAssertsIcollIrq()
    {
        var icoll = new IcollController();
        var pwr = new PowerController(icoll);
        bool irqAsserted = false;
        icoll.OnIrqLineChanged = a => irqAsserted = a;

        // Unreset ICOLL + enable VDDD brownout IRQ in both ICOLL (PRIORITYn @ 0x60 + (irq>>2)*0x10) and POWER
        icoll.Write32(0x028u, 0xC000_0000u);
        icoll.Write32(0x024u, 1u << 16); // IRQ_FINAL_ENABLE
        int irq = StmpIrq.VdddBrownout;
        icoll.Write32(0x064u + (uint)(irq >> 2) * 0x10u, 1u << ((irq & 3) * 8 + 2)); // ENABLE
        pwr.Write32(0x004u, 1u << 6); // ENIRQ_VDDD_BO

        Assert.False(irqAsserted);
        pwr.InjectBrownout(StmpIrq.VdddBrownout);
        Assert.True(irqAsserted);

        // Clearing IRQ status bit deasserts line
        pwr.Write32(0x008u, 1u << 7);
        Assert.False(irqAsserted);
    }

    [Fact]
    public void Ocotp_EnforcesRdBankOpenAndReturnsBadaBadaWhenClosed()
    {
        var otp = new OcotpController();
        // Reading ROM0 (0x1A0) while RD_BANK_OPEN=0 returns 0xBADA_BADA and sets CTRL.ERROR (bit 9)
        Assert.Equal(0xBADA_BADAu, otp.Read32(0x1A0u));
        Assert.NotEqual(0u, otp.Read32(0x000u) & (1u << 9));

        // Clear ERROR, open bank -> ROM0 returns boot mode word (0x0400_0000)
        otp.Write32(0x008u, 1u << 9);
        otp.Write32(0x004u, 1u << 12);
        Assert.Equal(0x0400_0000u, otp.Read32(0x1A0u));
    }

    [Fact]
    public void Rtc_WatchdogCountsDownAndTriggersReset()
    {
        ulong us = 0;
        var icoll = new IcollController();
        var rtc = new RtcController(icoll, () => us);
        bool resetFired = false;
        rtc.WatchdogResetRequested += () => resetFired = true;

        rtc.Write32(0x50u, 5u);       // WATCHDOG = 5 ms
        rtc.Write32(0x04u, 1u << 4);  // CTRL.WATCHDOGEN = 1 (bit 4 must stay set!)
        Assert.NotEqual(0u, rtc.Read32(0x00u) & (1u << 4));

        us += 4000; rtc.AdvanceMicroseconds(4000.0);
        Assert.False(resetFired);
        Assert.Equal(1u, rtc.Read32(0x50u));

        us += 1000; rtc.AdvanceMicroseconds(1000.0);
        Assert.True(resetFired);
    }

    [Fact]
    public void Lradc_DecodesCtrl4MuxAndDivideByTwo()
    {
        var icoll = new IcollController();
        var pwr = new PowerController(icoll) { Usb5vConnected = true };
        var adc = new LradcController(icoll, pwr);
        adc.Write32(0x008u, 0xC000_0000u); // unreset/ungate

        // Map virtual ch5 -> physical ch15 (VDD5V, built-in 4:1 divider -> 1250 mV -> ~2767 counts)
        adc.Write32(0x148u, 0xFu << 20);
        adc.Write32(0x144u, 15u << 20);
        adc.Write32(0x004u, 1u << 5); // schedule ch5
        uint full = adc.Read32(0x50u + 5u * 0x10u) & 0x3FFFFu;
        Assert.InRange(full, 2740u, 2795u);

        // Enable DIVIDE_BY_TWO on virtual ch5 -> halves reading
        adc.Write32(0x024u, 1u << (24 + 5));
        adc.Write32(0x004u, 1u << 5);
        uint half = adc.Read32(0x50u + 5u * 0x10u) & 0x3FFFFu;
        Assert.InRange(half, 1365u, 1405u);
    }
}
