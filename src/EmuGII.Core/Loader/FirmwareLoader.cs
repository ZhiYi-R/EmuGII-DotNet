using System.Buffers.Binary;
using System.Security.Cryptography;
using EmuGII.Core.Memory;

namespace EmuGII.Core.Loader;

/// <summary>
/// Loads ARM32 ELF images (rom.elf) and SigmaTel Boot Images (.sb v1, e.g. OSLoader.sb)
/// into physical OCRAM, and can also synthesize unencrypted zero-key .sb images from ELF
/// for real STMP3770 BootROM cold-boot testing.
/// </summary>
public static class FirmwareLoader
{
    private const uint ElfMagic = 0x464C457Fu; // "\x7FELF"
    private const uint PtLoad = 1u;

    public static bool IsElf(ReadOnlySpan<byte> data) =>
        data.Length >= 52 && BinaryPrimitives.ReadUInt32LittleEndian(data) == ElfMagic;

    public static bool IsSbImage(ReadOnlySpan<byte> data) =>
        data.Length >= 96 && data.Slice(20, 4).SequenceEqual("STMP"u8);

    /// <summary>
    /// Loads a 32-bit little-endian ELF (rom.elf) into MemoryBus OCRAM and returns the entry address.
    /// </summary>
    public static uint LoadElfToBus(ReadOnlySpan<byte> elf, MemoryBus bus)
    {
        if (!IsElf(elf)) throw new InvalidDataException("Not a valid ELF image.");
        if (elf[4] != 1 || elf[5] != 1) throw new InvalidDataException("Expected 32-bit little-endian ELF.");

        uint entry = BinaryPrimitives.ReadUInt32LittleEndian(elf[24..]);
        uint phOff = BinaryPrimitives.ReadUInt32LittleEndian(elf[28..]);
        ushort phEntSize = BinaryPrimitives.ReadUInt16LittleEndian(elf[42..]);
        ushort phNum = BinaryPrimitives.ReadUInt16LittleEndian(elf[44..]);

        for (int i = 0; i < phNum; i++)
        {
            int off = (int)(phOff + i * phEntSize);
            if (off + 32 > elf.Length) break;

            uint pType = BinaryPrimitives.ReadUInt32LittleEndian(elf[off..]);
            if (pType != PtLoad) continue;

            uint pOffset = BinaryPrimitives.ReadUInt32LittleEndian(elf[(off + 4)..]);
            uint pVaddr = BinaryPrimitives.ReadUInt32LittleEndian(elf[(off + 8)..]);
            uint pPaddr = BinaryPrimitives.ReadUInt32LittleEndian(elf[(off + 12)..]);
            uint pFileSz = BinaryPrimitives.ReadUInt32LittleEndian(elf[(off + 16)..]);
            uint pMemSz = BinaryPrimitives.ReadUInt32LittleEndian(elf[(off + 20)..]);

            uint dstAddr = pPaddr != 0u ? pPaddr : pVaddr;
            if (pFileSz > 0 && pOffset + pFileSz <= (uint)elf.Length)
            {
                bus.DmaWriteBytes(dstAddr, elf.Slice((int)pOffset, (int)pFileSz));
            }
            if (pMemSz > pFileSz)
            {
                byte[] zeros = new byte[pMemSz - pFileSz];
                bus.DmaWriteBytes(dstAddr + pFileSz, zeros);
            }
        }
        return entry;
    }

    /// <summary>
    /// Parses and executes a SigmaTel Boot Image v1 (.sb, e.g. OSLoader.sb) directly into MemoryBus OCRAM,
    /// returning the jump entry address. Defaults to the all-zero AES-128 OTP key (standard for ExistOS OSLoader.sb).
    /// </summary>
    public static uint LoadSbToBus(ReadOnlySpan<byte> sb, MemoryBus bus, byte[]? otpKey = null)
    {
        if (!IsSbImage(sb)) throw new InvalidDataException("Not a valid SigmaTel .sb image.");

        uint sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(sb[46..]);
        uint firstBootTagBlock = BinaryPrimitives.ReadUInt32LittleEndian(sb[32..]);
        uint keyCount = BinaryPrimitives.ReadUInt16LittleEndian(sb[40..]);
        uint keyDictBlock = BinaryPrimitives.ReadUInt16LittleEndian(sb[42..]);

        bool hasKeys = keyCount > 0;
        byte[] dek = new byte[16];
        byte[] hdrIv = sb.Slice(0, 16).ToArray();
        if (hasKeys)
        {
            byte[] k = otpKey ?? new byte[16];
            int dictOff = (int)(keyDictBlock * 16u);
            byte[] encDek = sb.Slice(dictOff + 16, 16).ToArray();
            dek = AesCbcDecrypt(encDek, k, hdrIv);
        }

        uint entryPc = 0u;
        bool secCleartext = !hasKeys;
        byte[] curIv = (byte[])hdrIv.Clone();
        using var aes = Aes.Create();
        aes.Key = dek;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;

        int pos = (int)(firstBootTagBlock * 16u);
        while (pos + 16 <= sb.Length)
        {
            // First block at section boundary is TAG (encrypted with hdrIv when hasKeys)
            byte[] cmdBlock;
            if (pos == (int)(firstBootTagBlock * 16u) && hasKeys)
            {
                byte[] tagIv = (byte[])hdrIv.Clone();
                cmdBlock = DecryptBlocks(aes, sb.Slice(pos, 16), ref tagIv);
                curIv = (byte[])hdrIv.Clone();
            }
            else
            {
                cmdBlock = secCleartext
                    ? sb.Slice(pos, 16).ToArray()
                    : DecryptBlocks(aes, sb.Slice(pos, 16), ref curIv);
            }
            pos += 16;

            byte tag = cmdBlock[1];
            uint addr = BinaryPrimitives.ReadUInt32LittleEndian(cmdBlock.AsSpan(4, 4));
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(cmdBlock.AsSpan(8, 4));
            uint data = BinaryPrimitives.ReadUInt32LittleEndian(cmdBlock.AsSpan(12, 4));

            switch (tag)
            {
                case 0x00: // NOP
                    break;
                case 0x01: // TAG (section marker)
                    secCleartext = !hasKeys || (data & 2u) != 0;
                    curIv = (byte[])hdrIv.Clone();
                    break;
                case 0x02: // LOAD
                {
                    int paddedLen = (int)((count + 15u) & ~15u);
                    if (pos + paddedLen > sb.Length) return entryPc;
                    byte[] payload = secCleartext
                        ? sb.Slice(pos, paddedLen).ToArray()
                        : DecryptBlocks(aes, sb.Slice(pos, paddedLen), ref curIv);
                    pos += paddedLen;
                    bus.DmaWriteBytes(addr, payload.AsSpan(0, (int)count));
                    break;
                }
                case 0x03: // FILL
                {
                    for (uint i = 0; i < count; i += 4)
                    {
                        bus.DmaWrite32(addr + i, data);
                    }
                    break;
                }
                case 0x04: // JUMP
                case 0x05: // CALL
                    entryPc = addr;
                    return entryPc;
                default:
                    if (sectionCount == 0) return entryPc;
                    break;
            }
        }
        return entryPc;
    }

    /// <summary>
    /// Extracts a flat binary image from an ARM32 ELF starting at physical base 0x0000_0000
    /// and packs it as a valid zero-key (`elftosb -z`, nr_keys=1) SigmaTel .sb v1.1 boot stream
    /// compatible with the real STMP3770 Mask BootROM (stmp3770ROM.bin).
    /// </summary>
    public static byte[] BuildUnencryptedSbFromElf(ReadOnlySpan<byte> elf)
    {
        if (!IsElf(elf)) throw new InvalidDataException("Not a valid ELF image.");

        uint entry = BinaryPrimitives.ReadUInt32LittleEndian(elf[24..]);
        uint phOff = BinaryPrimitives.ReadUInt32LittleEndian(elf[28..]);
        ushort phEntSize = BinaryPrimitives.ReadUInt16LittleEndian(elf[42..]);
        ushort phNum = BinaryPrimitives.ReadUInt16LittleEndian(elf[44..]);

        // Collect PT_LOAD segments into one contiguous buffer (rom.elf loads at 0x0000)
        uint maxEnd = 0;
        for (int i = 0; i < phNum; i++)
        {
            int off = (int)(phOff + i * phEntSize);
            if (BinaryPrimitives.ReadUInt32LittleEndian(elf[off..]) != PtLoad) continue;
            uint pPaddr = BinaryPrimitives.ReadUInt32LittleEndian(elf[(off + 12)..]);
            uint pFileSz = BinaryPrimitives.ReadUInt32LittleEndian(elf[(off + 16)..]);
            if (pPaddr + pFileSz > maxEnd) maxEnd = pPaddr + pFileSz;
        }
        byte[] flat = new byte[maxEnd];
        for (int i = 0; i < phNum; i++)
        {
            int off = (int)(phOff + i * phEntSize);
            if (BinaryPrimitives.ReadUInt32LittleEndian(elf[off..]) != PtLoad) continue;
            uint pOffset = BinaryPrimitives.ReadUInt32LittleEndian(elf[(off + 4)..]);
            uint pPaddr = BinaryPrimitives.ReadUInt32LittleEndian(elf[(off + 12)..]);
            uint pFileSz = BinaryPrimitives.ReadUInt32LittleEndian(elf[(off + 16)..]);
            elf.Slice((int)pOffset, (int)pFileSz).CopyTo(flat.AsSpan((int)pPaddr));
        }

        // Build zero-key (`elftosb -z`) .sb v1.1 stream matching ExistOS tools/sbtools/sb.h & sb.c:
        // Header (6 blocks = 96B) + Section Header Table (1 block = 16B) + Key Dictionary (2 blocks = 32B) +
        // TAG (1 block) + Section Body (LOAD + paddedPayload + JUMP) + Trailing SHA-1 signature (2 blocks = 32B).
        int paddedPayloadLen = (flat.Length + 15) & ~15;
        int secBodyBlocks = 1 + (paddedPayloadLen / 16) + 1; // LOAD + payload + JUMP
        const int headerBlocks = 6;
        const int secTableBlocks = 1;
        const int keyDictBlock = headerBlocks + secTableBlocks;      // block 7
        const int keyDictBlocks = 2;                                 // 1 key entry = 32B = 2 blocks
        const int firstBootTagBlock = keyDictBlock + keyDictBlocks;  // block 9
        const int secBodyStartBlock = firstBootTagBlock + 1;         // block 10
        int totalBlocks = secBodyStartBlock + secBodyBlocks + 2;     // + 2 blocks (32B) trailing SHA-1

        byte[] sb = new byte[totalBlocks * 16];
        byte[] zeroKey = new byte[16];
        byte[] realKey = [0x10, 0x32, 0x54, 0x76, 0x98, 0xBA, 0xDC, 0xFE, 0x01, 0x23, 0x45, 0x67, 0x89, 0xAB, 0xCD, 0xEF];

        // Header (offset 0..95) per struct sb_header_t in tools/sbtools/sb.h
        "STMP"u8.CopyTo(sb.AsSpan(20, 4));
        sb[24] = 1; // major_ver = 1
        sb[25] = 1; // minor_ver = 1
        BinaryPrimitives.WriteUInt16LittleEndian(sb.AsSpan(26), 0);                    // flags
        BinaryPrimitives.WriteUInt32LittleEndian(sb.AsSpan(28), (uint)totalBlocks);    // image_size (blocks)
        BinaryPrimitives.WriteUInt32LittleEndian(sb.AsSpan(32), firstBootTagBlock);    // first_boot_tag_off
        BinaryPrimitives.WriteUInt32LittleEndian(sb.AsSpan(36), 0u);                   // first_boot_sec_id
        BinaryPrimitives.WriteUInt16LittleEndian(sb.AsSpan(40), 1);                    // nr_keys = 1 (elftosb -z)
        BinaryPrimitives.WriteUInt16LittleEndian(sb.AsSpan(42), keyDictBlock);         // key_dict_off (7)
        BinaryPrimitives.WriteUInt16LittleEndian(sb.AsSpan(44), headerBlocks);         // header_size (6)
        BinaryPrimitives.WriteUInt16LittleEndian(sb.AsSpan(46), 1);                    // nr_sections (1)
        BinaryPrimitives.WriteUInt16LittleEndian(sb.AsSpan(48), 1);                    // sec_hdr_size (1)
        "sgtl"u8.CopyTo(sb.AsSpan(52, 4));                                             // rand_pad0[2..5] = "sgtl" (required for v1.1)
        BinaryPrimitives.WriteUInt16LittleEndian(sb.AsSpan(88), 0x0050);               // drive_tag = 0x50

        // Header SHA-1 over [20..96) -> [0..20)
        SHA1.HashData(sb.AsSpan(20, 76), sb.AsSpan(0, 20));
        byte[] cryptoIv = sb.AsSpan(0, 16).ToArray();

        // Section 0 header at block 6 (offset 96..111)
        const uint secFlags = 0x01u; // SECTION_BOOTABLE (encrypted with realKey, standard elftosb -z)
        BinaryPrimitives.WriteUInt32LittleEndian(sb.AsSpan(96), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(sb.AsSpan(100), secBodyStartBlock);
        BinaryPrimitives.WriteUInt32LittleEndian(sb.AsSpan(104), (uint)secBodyBlocks);
        BinaryPrimitives.WriteUInt32LittleEndian(sb.AsSpan(108), secFlags);

        // Key Dictionary Entry 0 at block 7..8 (offset 112..143):
        //   hdr_cbc_mac = CBC-MAC(sb[0..112], key=zeroKey, iv=0)
        //   key         = AES-CBC-ENC(realKey, key=zeroKey, iv=cryptoIv)
        byte[] hdrCbcMac = AesCbcMac(sb.AsSpan(0, keyDictBlock * 16), zeroKey, new byte[16]);
        byte[] encRealKey = AesCbcEncrypt(realKey, zeroKey, cryptoIv);
        hdrCbcMac.CopyTo(sb.AsSpan(keyDictBlock * 16, 16));
        encRealKey.CopyTo(sb.AsSpan(keyDictBlock * 16 + 16, 16));

        int p = firstBootTagBlock * 16;

        // 1. TAG command (SB_INST_TAG = 0x1), encrypted with realKey & cryptoIv
        Span<byte> tagCmd = sb.AsSpan(p, 16);
        tagCmd[1] = 0x01; // SB_INST_TAG
        BinaryPrimitives.WriteUInt16LittleEndian(tagCmd[2..], 0x0001); // SB_INST_LAST_TAG
        BinaryPrimitives.WriteUInt32LittleEndian(tagCmd[4..], 0u);     // identifier
        BinaryPrimitives.WriteUInt32LittleEndian(tagCmd[8..], (uint)secBodyBlocks);
        BinaryPrimitives.WriteUInt32LittleEndian(tagCmd[12..], secFlags);
        tagCmd[0] = ComputeCmdChecksum(tagCmd);
        AesCbcEncrypt(tagCmd.ToArray(), realKey, cryptoIv).CopyTo(tagCmd);
        p += 16;

        // Section body uses chained CBC starting from cryptoIv
        byte[] curIv = (byte[])cryptoIv.Clone();
        using var aes = Aes.Create();
        aes.Key = realKey;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;

        // 2. LOAD command (SB_INST_LOAD = 0x2)
        Span<byte> loadCmd = sb.AsSpan(p, 16);
        loadCmd[1] = 0x02; // SB_INST_LOAD
        BinaryPrimitives.WriteUInt32LittleEndian(loadCmd[4..], 0u); // dest addr = 0x0000
        BinaryPrimitives.WriteUInt32LittleEndian(loadCmd[8..], (uint)flat.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(loadCmd[12..], ComputeCrc32(flat, paddedPayloadLen));
        loadCmd[0] = ComputeCmdChecksum(loadCmd);
        EncryptBlocks(aes, loadCmd, ref curIv).CopyTo(loadCmd);
        p += 16;

        byte[] payloadBuf = new byte[paddedPayloadLen];
        flat.CopyTo(payloadBuf.AsSpan());
        EncryptBlocks(aes, payloadBuf, ref curIv).CopyTo(sb.AsSpan(p, paddedPayloadLen));
        p += paddedPayloadLen;

        // 3. JUMP command (SB_INST_JUMP = 0x4)
        Span<byte> jumpCmd = sb.AsSpan(p, 16);
        jumpCmd[1] = 0x04; // SB_INST_JUMP
        BinaryPrimitives.WriteUInt32LittleEndian(jumpCmd[4..], entry);
        jumpCmd[0] = ComputeCmdChecksum(jumpCmd);
        EncryptBlocks(aes, jumpCmd, ref curIv).CopyTo(jumpCmd);
        p += 16;

        // Whole-image SHA-1 over [0..p) -> 32B block encrypted with realKey & cryptoIv
        byte[] finalSig = new byte[32];
        SHA1.HashData(sb.AsSpan(0, p), finalSig.AsSpan(0, 20));
        AesCbcEncrypt(finalSig, realKey, cryptoIv).CopyTo(sb.AsSpan(p, 32));

        return sb;
    }

    private static byte ComputeCmdChecksum(ReadOnlySpan<byte> cmd16)
    {
        uint sum = 0x5Au;
        for (int i = 1; i < 16; i++) sum += cmd16[i];
        return (byte)(sum & 0xFFu);
    }

    /// <summary>
    /// SigmaTel / MPEG-2 MSB-first CRC-32 (poly 0x04C11DB7, init 0xFFFFFFFF, no final XOR)
    /// matching ExistOS tools/sbtools/crc.c and STMP3770 BootROM.
    /// </summary>
    public static uint ComputeCrc32(ReadOnlySpan<byte> data, int paddedLen)
    {
        uint crc = 0xFFFF_FFFFu;
        for (int i = 0; i < paddedLen; i++)
        {
            byte b = i < data.Length ? data[i] : (byte)0;
            crc ^= (uint)b << 24;
            for (int k = 0; k < 8; k++)
            {
                crc = (crc & 0x8000_0000u) != 0 ? (crc << 1) ^ 0x04C1_1DB7u : (crc << 1);
            }
        }
        return crc;
    }

    private static byte[] AesCbcEncrypt(byte[] input, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        using var enc = aes.CreateEncryptor();
        return enc.TransformFinalBlock(input, 0, input.Length);
    }

    private static byte[] AesCbcMac(ReadOnlySpan<byte> input, byte[] key, byte[] iv)
    {
        byte[] ct = AesCbcEncrypt(input.ToArray(), key, iv);
        return ct[^16..];
    }

    private static byte[] AesCbcDecrypt(byte[] input, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        using var dec = aes.CreateDecryptor();
        return dec.TransformFinalBlock(input, 0, input.Length);
    }

    private static byte[] EncryptBlocks(Aes aes, ReadOnlySpan<byte> plain, ref byte[] iv)
    {
        byte[] input = plain.ToArray();
        aes.IV = iv;
        using var enc = aes.CreateEncryptor();
        byte[] cipher = enc.TransformFinalBlock(input, 0, input.Length);
        iv = cipher[^16..];
        return cipher;
    }

    private static byte[] DecryptBlocks(Aes aes, ReadOnlySpan<byte> cipher, ref byte[] iv)
    {
        byte[] input = cipher.ToArray();
        aes.IV = iv;
        using var dec = aes.CreateDecryptor();
        byte[] plain = dec.TransformFinalBlock(input, 0, input.Length);
        iv = input[^16..];
        return plain;
    }
}
