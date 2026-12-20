using System.Buffers.Binary;
using System.Security.Cryptography;
using EmuGII.Core.Memory;

namespace EmuGII.Core.Peripherals;

/// <summary>
/// STMP3770 Data Co-Processor (DCP) at APBH slot 0x0A (0x8002_8000).
/// Datasheet Chapter 15 (p.457-524).
/// Implements 4-channel work packet DMA for Memcopy, AES-128 ECB/CBC, streaming SHA-1, and CRC-32
/// so real STMP3770 Mask BootROM (stmp3770ROM.bin) can verify and unpack .sb firmware streams.
/// </summary>
public sealed class DcpController : StmpRegisterBlock
{
    public override string Name => "DCP";

    private const int NumChannels = 4;

    private sealed class ChannelState
    {
        public uint CmdPtr;
        public byte Semaphore;
        public uint Stat;
        public uint Opts;
        public readonly byte[] CbcIv = new byte[16];
        public IncrementalHash? Sha1;
        public uint Crc32 = 0xFFFF_FFFFu;
    }

    private readonly MemoryBus _bus;
    private readonly IcollController _icoll;
    private readonly ChannelState[] _ch = new ChannelState[NumChannels];
    private readonly uint[,] _keyRam = new uint[4, 4]; // 4 keys x 4 words (128-bit)
    private readonly uint[] _packetStatus = new uint[7];

    private uint _ctrl;
    private uint _stat;
    private uint _channelCtrl;
    private uint _context;
    private uint _keyIndexReg;

    public byte[] OtpCryptoKey { get; } = new byte[16]; // All-zero OTP key for unencrypted .sb

    public DcpController(MemoryBus bus, IcollController icoll)
    {
        _bus = bus;
        _icoll = icoll;
        for (int i = 0; i < NumChannels; i++) _ch[i] = new ChannelState();
        Reset();
    }

    public override void Reset()
    {
        _ctrl = BitSftrst | BitClkgate | (1u << 29) | (1u << 28) | (1u << 23); // PRESENT_CRYPTO | PRESENT_CSC | GATHER
        _stat = 0u;
        _channelCtrl = 0u;
        _context = 0u;
        _keyIndexReg = 0u;
        Array.Clear(_packetStatus);
        for (int i = 0; i < NumChannels; i++)
        {
            _ch[i].CmdPtr = 0;
            _ch[i].Semaphore = 0;
            _ch[i].Stat = 0;
            _ch[i].Opts = 0;
            Array.Clear(_ch[i].CbcIv);
            _ch[i].Sha1?.Dispose();
            _ch[i].Sha1 = null;
            _ch[i].Crc32 = 0xFFFF_FFFFu;
        }
        SyncIrq();
    }

    private void SyncIrq()
    {
        uint en = _ctrl & 0xFu;
        bool ch0 = (_stat & 1u) != 0 && (en & 1u) != 0;
        bool other = (_stat & 0xEu & en) != 0;
        bool merged = (_channelCtrl & (1u << 16)) != 0;
        if (merged)
        {
            _icoll.SetIrq(StmpIrq.Dcp, ch0 || other);
            _icoll.SetIrq(StmpIrq.DcpVmi, false);
        }
        else
        {
            _icoll.SetIrq(StmpIrq.DcpVmi, ch0);
            _icoll.SetIrq(StmpIrq.Dcp, other);
        }
    }

    private void RunChannel(int idx)
    {
        if ((_ctrl & (BitSftrst | BitClkgate)) != 0) return;
        if ((_channelCtrl & (1u << idx)) == 0) return;

        var ch = _ch[idx];
        int guard = 0;
        while (ch.Semaphore > 0 && guard++ < 64)
        {
            uint pktAddr = ch.CmdPtr;
            if (pktAddr == 0u) break;

            uint nextPtr = _bus.DmaRead32(pktAddr + 0x00u);
            uint ctrl0 = _bus.DmaRead32(pktAddr + 0x04u);
            uint ctrl1 = _bus.DmaRead32(pktAddr + 0x08u);
            uint srcAddr = _bus.DmaRead32(pktAddr + 0x0Cu);
            uint dstAddr = _bus.DmaRead32(pktAddr + 0x10u);
            uint bufSize = _bus.DmaRead32(pktAddr + 0x14u);
            uint payloadPtr = _bus.DmaRead32(pktAddr + 0x18u);

            _packetStatus[0] = nextPtr;
            _packetStatus[1] = ctrl0;
            _packetStatus[2] = ctrl1;
            _packetStatus[3] = srcAddr;
            _packetStatus[4] = dstAddr;
            _packetStatus[5] = bufSize;
            _packetStatus[6] = payloadPtr;

            uint pktStat = ExecuteWorkPacket(ch, ctrl0, ctrl1, srcAddr, dstAddr, bufSize, payloadPtr);

            // Write completion status back to descriptor offset 0x1C (COMPLETE bit 0 = 1)
            _bus.DmaWrite32(pktAddr + 0x1Cu, pktStat | 1u);
            ch.Stat |= pktStat & ~1u;

            bool decrSema = (ctrl0 & (1u << 1)) != 0;
            bool chain = (ctrl0 & (1u << 2)) != 0;
            bool chainCont = (ctrl0 & (1u << 3)) != 0;
            bool irqEn = (ctrl0 & 1u) != 0;

            if (decrSema && ch.Semaphore > 0) ch.Semaphore--;
            if (chain) ch.CmdPtr = nextPtr;
            else if (chainCont) ch.CmdPtr = pktAddr + 0x20u;

            if (irqEn || (pktStat & 0x7Eu) != 0)
            {
                _stat |= (1u << idx);
                SyncIrq();
            }

            if ((pktStat & 0x7Eu) != 0 || (!chain && !chainCont))
            {
                break;
            }
        }
    }

    private uint ExecuteWorkPacket(ChannelState ch, uint ctrl0, uint ctrl1,
                                   uint srcAddr, uint dstAddr, uint bufSize, uint payloadPtr)
    {
        bool enableMemcopy = (ctrl0 & (1u << 4)) != 0;
        bool enableCipher = (ctrl0 & (1u << 5)) != 0;
        bool enableHash = (ctrl0 & (1u << 6)) != 0;
        bool cipherEncrypt = (ctrl0 & (1u << 8)) != 0;
        bool cipherInit = (ctrl0 & (1u << 9)) != 0;
        bool otpKey = (ctrl0 & (1u << 10)) != 0;
        bool payloadKey = (ctrl0 & (1u << 11)) != 0;
        bool hashInit = (ctrl0 & (1u << 12)) != 0;
        bool hashTerm = (ctrl0 & (1u << 13)) != 0;
        bool hashCheck = (ctrl0 & (1u << 14)) != 0;
        bool hashOutput = (ctrl0 & (1u << 15)) != 0;
        bool constFill = (ctrl0 & (1u << 16)) != 0;
        bool keyByteSwap = (ctrl0 & (1u << 18)) != 0;
        bool keyWordSwap = (ctrl0 & (1u << 19)) != 0;
        bool inByteSwap = (ctrl0 & (1u << 20)) != 0;
        bool inWordSwap = (ctrl0 & (1u << 21)) != 0;
        bool outByteSwap = (ctrl0 & (1u << 22)) != 0;
        bool outWordSwap = (ctrl0 & (1u << 23)) != 0;

        byte[] srcData = bufSize > 0 ? new byte[bufSize] : [];
        if (bufSize > 0)
        {
            if (constFill)
            {
                Span<byte> w = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(w, srcAddr);
                for (uint i = 0; i < bufSize; i += 4)
                {
                    int rem = (int)Math.Min(4u, bufSize - i);
                    w[..rem].CopyTo(srcData.AsSpan((int)i, rem));
                }
            }
            else
            {
                _bus.DmaReadBytes(srcAddr, srcData);
            }
        }

        if (inByteSwap) SwapBytesInWords(srcData);
        if (inWordSwap) SwapWordsInBlocks16(srcData);

        byte[] outData = srcData;
        uint payloadOff = 0u;

        // 1. Memcopy only
        if (enableMemcopy && !enableCipher && bufSize > 0)
        {
            byte[] copy = (byte[])srcData.Clone();
            if (outByteSwap) SwapBytesInWords(copy);
            if (outWordSwap) SwapWordsInBlocks16(copy);
            _bus.DmaWriteBytes(dstAddr, copy);
            outData = copy;
        }

        // 2. AES-128 Cipher (ECB / CBC)
        if (enableCipher)
        {
            uint cipherMode = (ctrl1 >> 4) & 0xFu; // 0=ECB, 1=CBC
            uint keySelect = (ctrl1 >> 8) & 0xFFu;

            byte[] key = new byte[16];
            if (payloadKey)
            {
                _bus.DmaReadBytes(payloadPtr + payloadOff, key);
                payloadOff += 16u;
            }
            else if (otpKey)
            {
                OtpCryptoKey.CopyTo(key, 0);
            }
            else
            {
                int slot = (int)(keySelect & 3u);
                for (int w = 0; w < 4; w++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(key.AsSpan(w * 4, 4), _keyRam[slot, w]);
                }
            }

            if (keyByteSwap) SwapBytesInWords(key);
            if (keyWordSwap) SwapWordsInBlocks16(key);

            if (cipherMode == 1u && cipherInit)
            {
                _bus.DmaReadBytes(payloadPtr + payloadOff, ch.CbcIv);
                payloadOff += 16u;
                if (keyByteSwap) SwapBytesInWords(ch.CbcIv);
                if (keyWordSwap) SwapWordsInBlocks16(ch.CbcIv);
            }

            if (bufSize > 0 && (bufSize & 15u) == 0)
            {
                using var aes = Aes.Create();
                aes.Key = key;
                aes.Padding = PaddingMode.None;
                aes.Mode = cipherMode == 1u ? CipherMode.CBC : CipherMode.ECB;
                if (cipherMode == 1u) aes.IV = ch.CbcIv;

                using var xform = cipherEncrypt ? aes.CreateEncryptor() : aes.CreateDecryptor();
                byte[] transformed = xform.TransformFinalBlock(srcData, 0, srcData.Length);

                if (cipherMode == 1u)
                {
                    // Update chained CBC IV for subsequent work packets
                    if (cipherEncrypt)
                        transformed.AsSpan(transformed.Length - 16, 16).CopyTo(ch.CbcIv);
                    else
                        srcData.AsSpan(srcData.Length - 16, 16).CopyTo(ch.CbcIv);
                }

                outData = (byte[])transformed.Clone();
                if (outByteSwap) SwapBytesInWords(transformed);
                if (outWordSwap) SwapWordsInBlocks16(transformed);
                _bus.DmaWriteBytes(dstAddr, transformed);
            }
        }

        // 3. Hashing (SHA-1 or CRC-32)
        uint statusBits = 0u;
        if (enableHash)
        {
            uint hashSelect = (ctrl1 >> 16) & 0xFu; // 0=SHA-1, 1=CRC32
            byte[] hashInput = hashOutput ? outData : srcData;

            if (hashSelect == 0u) // SHA-1
            {
                if (hashInit || ch.Sha1 is null)
                {
                    ch.Sha1?.Dispose();
                    ch.Sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                }
                if (hashInput.Length > 0)
                {
                    ch.Sha1.AppendData(hashInput);
                }
                if (hashTerm)
                {
                    byte[] digest = ch.Sha1.GetHashAndReset();
                    // STMP3770 DCP stores SHA-1 digest in reversed byte order (MSB at offset 19) unless swapped
                    Array.Reverse(digest);
                    if (hashCheck)
                    {
                        byte[] expected = new byte[20];
                        _bus.DmaReadBytes(payloadPtr + payloadOff, expected);
                        if (!expected.AsSpan().SequenceEqual(digest))
                        {
                            statusBits |= (1u << 1); // HASH_MISMATCH
                        }
                    }
                    else if (payloadPtr != 0u)
                    {
                        _bus.DmaWriteBytes(payloadPtr, digest);
                    }
                }
            }
            else if (hashSelect == 1u) // CRC-32 (SigmaTel / MPEG-2 MSB-first 0x04C11DB7)
            {
                if (hashInit) ch.Crc32 = 0xFFFF_FFFFu;
                uint crc = ch.Crc32;
                for (int i = 0; i < hashInput.Length; i++)
                {
                    crc ^= (uint)hashInput[i] << 24;
                    for (int b = 0; b < 8; b++)
                    {
                        crc = (crc & 0x8000_0000u) != 0 ? (crc << 1) ^ 0x04C1_1DB7u : (crc << 1);
                    }
                }
                ch.Crc32 = crc;
                if (hashTerm)
                {
                    if (hashCheck)
                    {
                        uint expected = _bus.DmaRead32(payloadPtr + payloadOff);
                        if (expected != crc) statusBits |= (1u << 1);
                    }
                    else if (payloadPtr != 0u)
                    {
                        _bus.DmaWrite32(payloadPtr, crc);
                    }
                }
            }
        }

        return statusBits;
    }

    private static void SwapBytesInWords(byte[] data)
    {
        for (int i = 0; i + 3 < data.Length; i += 4)
        {
            (data[i], data[i + 3]) = (data[i + 3], data[i]);
            (data[i + 1], data[i + 2]) = (data[i + 2], data[i + 1]);
        }
    }

    private static void SwapWordsInBlocks16(byte[] data)
    {
        for (int i = 0; i + 15 < data.Length; i += 16)
        {
            for (int b = 0; b < 4; b++)
            {
                (data[i + b], data[i + 12 + b]) = (data[i + 12 + b], data[i + b]);
                (data[i + 4 + b], data[i + 8 + b]) = (data[i + 8 + b], data[i + 4 + b]);
            }
        }
    }

    protected override uint ReadRegister(uint baseOffset)
    {
        if (baseOffset == 0x00u) return _ctrl;
        if (baseOffset == 0x10u) return _stat;
        if (baseOffset == 0x20u) return _channelCtrl;
        if (baseOffset == 0x30u) return 0x0000_0404u; // CAPABILITY0: 4 channels, 4 keys
        if (baseOffset == 0x40u) return 0x0003_0001u; // CAPABILITY1: SHA1+CRC32, AES128
        if (baseOffset == 0x50u) return _context;
        if (baseOffset == 0x60u) return _keyIndexReg;
        if (baseOffset >= 0x80u && baseOffset <= 0xE0u) return _packetStatus[(baseOffset - 0x80u) >> 4];

        if (baseOffset >= 0x100u && baseOffset < 0x200u)
        {
            int idx = (int)((baseOffset - 0x100u) >> 6);
            uint reg = (baseOffset - 0x100u) & 0x30u;
            var ch = _ch[idx];
            return reg switch
            {
                0x00u => ch.CmdPtr,
                0x10u => (uint)ch.Semaphore << 16,
                0x20u => ch.Stat,
                0x30u => ch.Opts,
                _ => 0u,
            };
        }
        return 0u;
    }

    protected override void WriteRegister(uint baseOffset, uint value)
    {
        switch (baseOffset)
        {
            case 0x00u:
                _ctrl = ApplySftrstClkgate(_ctrl, value, () =>
                {
                    _stat = 0u;
                    _channelCtrl = 0u;
                    for (int i = 0; i < NumChannels; i++)
                    {
                        _ch[i].Semaphore = 0;
                        _ch[i].Stat = 0;
                    }
                }) | (1u << 29) | (1u << 28);
                SyncIrq();
                break;
            case 0x10u:
                _stat = value;
                SyncIrq();
                break;
            case 0x20u:
                _channelCtrl = value;
                SyncIrq();
                break;
            case 0x50u: _context = value; break;
            case 0x60u: _keyIndexReg = value; break;
            case 0x70u:
            {
                int kIdx = (int)((_keyIndexReg >> 4) & 3u);
                int sub = (int)(_keyIndexReg & 3u);
                _keyRam[kIdx, sub] = value;
                _keyIndexReg = (_keyIndexReg & ~3u) | (uint)((sub + 1) & 3);
                break;
            }
            case >= 0x100u and < 0x200u:
            {
                int idx = (int)((baseOffset - 0x100u) >> 6);
                uint reg = (baseOffset - 0x100u) & 0x30u;
                var ch = _ch[idx];
                switch (reg)
                {
                    case 0x00u: ch.CmdPtr = value; break;
                    case 0x10u:
                        byte inc = (byte)(value & 0xFFu);
                        if (inc > 0)
                        {
                            ch.Semaphore = (byte)Math.Min(255, ch.Semaphore + inc);
                            RunChannel(idx);
                        }
                        break;
                    case 0x20u: ch.Stat = value; break;
                    case 0x30u: ch.Opts = value; break;
                }
                break;
            }
        }
    }
}
