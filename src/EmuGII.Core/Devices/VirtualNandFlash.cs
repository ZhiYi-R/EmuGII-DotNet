using System.Buffers.Binary;

namespace EmuGII.Core.Devices;

/// <summary>
/// Virtual 128 MiB SLC NAND Flash (1024 blocks x 64 pages x (2048 B data + 64 B spare/aux)).
/// Matches HP 39gII Samsung K9F1G08U0A geometry and STMP3770 NCB/LDLB/DBBT boot layout.
/// </summary>
public sealed class VirtualNandFlash
{
    public const int PageDataSize = 2048;
    public const int PageSpareSize = 64;
    public const int PageTotalSize = PageDataSize + PageSpareSize; // 2112 B
    public const int MetaSize = 19;
    public const int PagesPerBlock = 64;
    public const int TotalBlocks = 1024;
    public const int TotalPages = TotalBlocks * PagesPerBlock; // 65536

    // ID bytes: Maker=0xEC (Samsung), Device=0xF1 (1Gb 3.3V 8-bit),
    // Byte3=0x15 => 2 KiB page, 64 B spare, 128 KiB block, 64 pages/block (verified against stmp_gpmi.cpp:1112).
    private static readonly byte[] NandIdBytes = [0xEC, 0xF1, 0x00, 0x15, 0x40, 0x00];

    // Sparse block allocation: null block means fully erased (all 0xFF).
    private readonly byte[]?[] _blocks = new byte[]?[TotalBlocks];
    // Per-page programmed bitmap (false = erased all-0xFF, true = programmed)
    private readonly bool[] _pageProgrammed = new bool[TotalPages];

    // Active NAND command state machine
    private byte _lastCmd;
    private readonly byte[] _addrBytes = new byte[8];
    private int _addrCount;
    private uint _currentPage;
    private int _currentCol;
    private readonly byte[] _pageCache = new byte[PageTotalSize];
    private bool _readingId;
    private int _idIndex;
    private bool _readingStatus;
    private bool _programming;
    private int _progOffset;

    // Telemetry counters
    public ulong ReadPageCount { get; private set; }
    public ulong WritePageCount { get; private set; }
    public ulong EraseBlockCount { get; private set; }

    public VirtualNandFlash()
    {
        ResetCommandState();
    }

    public void ResetCommandState()
    {
        _lastCmd = 0;
        _addrCount = 0;
        _readingId = false;
        _idIndex = 0;
        _readingStatus = false;
        _programming = false;
        _progOffset = 0;
        Array.Fill(_pageCache, (byte)0xFF);
    }

    public void EraseAll()
    {
        Array.Clear(_blocks);
        Array.Clear(_pageProgrammed);
        ResetCommandState();
        ReadPageCount = WritePageCount = EraseBlockCount = 0;
    }

    public bool IsPageErased(uint page)
    {
        if (page >= TotalPages) return true;
        return !_pageProgrammed[page];
    }

    public void ReadPageDirect(uint page, Span<byte> dataDest, Span<byte> spareDest)
    {
        if (page >= TotalPages || !_pageProgrammed[page])
        {
            dataDest.Fill(0xFF);
            spareDest.Fill(0xFF);
            return;
        }
        int blk = (int)(page / PagesPerBlock);
        int pgInBlk = (int)(page % PagesPerBlock);
        var blkBuf = _blocks[blk];
        if (blkBuf is null)
        {
            dataDest.Fill(0xFF);
            spareDest.Fill(0xFF);
            return;
        }
        int off = pgInBlk * PageTotalSize;
        blkBuf.AsSpan(off, Math.Min(PageDataSize, dataDest.Length)).CopyTo(dataDest);
        blkBuf.AsSpan(off + PageDataSize, Math.Min(PageSpareSize, spareDest.Length)).CopyTo(spareDest);
    }

    public void WritePageDirect(uint page, ReadOnlySpan<byte> data, ReadOnlySpan<byte> spare)
    {
        if (page >= TotalPages) return;
        int blk = (int)(page / PagesPerBlock);
        int pgInBlk = (int)(page % PagesPerBlock);
        var blkBuf = _blocks[blk];
        if (blkBuf is null)
        {
            blkBuf = new byte[PagesPerBlock * PageTotalSize];
            Array.Fill(blkBuf, (byte)0xFF);
            _blocks[blk] = blkBuf;
        }

        int off = pgInBlk * PageTotalSize;
        int dLen = Math.Min(PageDataSize, data.Length);
        for (int i = 0; i < dLen; i++) blkBuf[off + i] &= data[i];
        int sLen = Math.Min(PageSpareSize, spare.Length);
        for (int i = 0; i < sLen; i++) blkBuf[off + PageDataSize + i] &= spare[i];
        _pageProgrammed[page] = true;
    }

    public void EraseBlockDirect(uint block)
    {
        if (block >= TotalBlocks) return;
        _blocks[block] = null;
        int basePage = (int)block * PagesPerBlock;
        Array.Clear(_pageProgrammed, basePage, PagesPerBlock);
        EraseBlockCount++;
    }

    // ---- Command/Address/Data Bus Interface (driven by GPMI) ----

    public void SendCommand(byte cmd)
    {
        _readingId = false;
        _readingStatus = false;

        switch (cmd)
        {
            case 0xFF: // Reset
                ResetCommandState();
                break;

            case 0x90: // Read ID
                _lastCmd = cmd;
                _addrCount = 0;
                _readingId = true;
                _idIndex = 0;
                break;

            case 0x70: // Read Status
                _readingStatus = true;
                break;

            case 0x00: // Read setup
                _lastCmd = cmd;
                _addrCount = 0;
                _programming = false;
                break;

            case 0x30: // Read execute
                DecodeColRowAddress(hasColumn: true);
                LoadPageIntoCache(_currentPage);
                ReadPageCount++;
                break;

            case 0x80: // Serial Data Input (Program setup)
                _lastCmd = cmd;
                _addrCount = 0;
                _programming = true;
                Array.Fill(_pageCache, (byte)0xFF);
                break;

            case 0x10: // Page Program confirm
                if (_programming)
                {
                    DecodeColRowAddress(hasColumn: true);
                    WritePageDirect(_currentPage,
                        _pageCache.AsSpan(0, PageDataSize),
                        _pageCache.AsSpan(PageDataSize, PageSpareSize));
                    WritePageCount++;
                    _programming = false;
                }
                break;

            case 0x60: // Block Erase setup
                _lastCmd = cmd;
                _addrCount = 0;
                _programming = false;
                break;

            case 0xD0: // Block Erase confirm
                if (_lastCmd == 0x60)
                {
                    DecodeColRowAddress(hasColumn: false);
                    EraseBlockDirect(_currentPage / PagesPerBlock);
                }
                break;

            default:
                _lastCmd = cmd;
                _addrCount = 0;
                break;
        }
    }

    public void SendAddress(byte addr)
    {
        if (_addrCount < _addrBytes.Length)
        {
            _addrBytes[_addrCount++] = addr;
        }
        if (_programming && _addrCount >= 2)
        {
            _progOffset = _addrBytes[0] | (_addrBytes[1] << 8);
        }
    }

    public void WriteDataByte(byte val)
    {
        if (_programming && (uint)_progOffset < (uint)PageTotalSize)
        {
            _pageCache[_progOffset++] = val;
        }
    }

    public byte ReadDataByte()
    {
        if (_readingStatus)
        {
            return 0xE0; // Write-protect disabled, Ready, Pass (bit0 == 0)
        }
        if (_readingId)
        {
            byte b = _idIndex < NandIdBytes.Length ? NandIdBytes[_idIndex++] : (byte)0x00;
            return b;
        }
        if ((uint)_currentCol < (uint)PageTotalSize)
        {
            return _pageCache[_currentCol++];
        }
        return 0xFF;
    }

    public uint CurrentPage => _currentPage;

    public bool LoadPageForEccRead(Span<byte> dataOut, Span<byte> auxOut, out bool isAllOnes)
    {
        isAllOnes = IsPageErased(_currentPage);
        ReadPageDirect(_currentPage, dataOut, auxOut);
        return true;
    }

    public void StageEccWritePayload(ReadOnlySpan<byte> data)
    {
        int len = Math.Min(PageDataSize, data.Length);
        data[..len].CopyTo(_pageCache.AsSpan(0, len));
        _progOffset = PageDataSize;
    }

    public void StageEccWriteAux(ReadOnlySpan<byte> aux)
    {
        int len = Math.Min(PageSpareSize, aux.Length);
        aux[..len].CopyTo(_pageCache.AsSpan(PageDataSize, len));
    }

    private void DecodeColRowAddress(bool hasColumn)
    {
        int rowIdx = hasColumn ? 2 : 0;
        _currentCol = hasColumn && _addrCount >= 2 ? (_addrBytes[0] | (_addrBytes[1] << 8)) : 0;
        uint row = 0u;
        if (_addrCount > rowIdx) row |= _addrBytes[rowIdx];
        if (_addrCount > rowIdx + 1) row |= (uint)_addrBytes[rowIdx + 1] << 8;
        if (_addrCount > rowIdx + 2) row |= (uint)_addrBytes[rowIdx + 2] << 16;
        _currentPage = row;
    }

    private void LoadPageIntoCache(uint page)
    {
        ReadPageDirect(page, _pageCache.AsSpan(0, PageDataSize), _pageCache.AsSpan(PageDataSize, PageSpareSize));
    }

    // ---- Host Helpers: Injecting ExistOS.sys, OSLoader.sb, NCB/LDLB/DBBT, and Save/Load ----

    public void WriteImagePages(uint startPage, ReadOnlySpan<byte> image, bool writeStmpMeta = false)
    {
        uint pages = (uint)((image.Length + PageDataSize - 1) / PageDataSize);
        if (pages == 0) return;

        // Erase covering blocks cleanly first
        uint firstBlock = startPage / PagesPerBlock;
        uint lastBlock = (startPage + pages - 1u) / PagesPerBlock;
        for (uint b = firstBlock; b <= lastBlock; b++)
        {
            EraseBlockDirect(b);
        }

        Span<byte> pageBuf = stackalloc byte[PageDataSize];
        Span<byte> metaBuf = stackalloc byte[PageSpareSize];
        metaBuf.Fill(0xFF);
        if (writeStmpMeta)
        {
            metaBuf[1] = 0x00;
            metaBuf[2] = (byte)'S';
            metaBuf[3] = (byte)'T';
            metaBuf[4] = (byte)'M';
            metaBuf[5] = (byte)'P';
        }

        for (uint i = 0; i < pages; i++)
        {
            pageBuf.Fill(0xFF);
            int srcOff = (int)(i * PageDataSize);
            int chunk = Math.Min(PageDataSize, image.Length - srcOff);
            image.Slice(srcOff, chunk).CopyTo(pageBuf);
            WritePageDirect(startPage + i, pageBuf, metaBuf);
        }
    }

    /// <summary>
    /// Formats STMP3770 BootROM NCB/LDLB/DBBT boot structures (matching ExistOS stmp37xxNandConf.cpp)
    /// so real stmp3770ROM.bin can cold-boot OSLoader.sb directly from virtual NAND.
    /// </summary>
    public void FormatStmpBootBlocks(uint loaderStartBlock, uint loaderPageCount)
    {
        WriteNcb(0);
        WriteNcb(4);
        WriteDbbt(16);
        WriteDbbt(19);
        WriteLdlb(8, loaderStartBlock * PagesPerBlock, loaderPageCount, 16 * PagesPerBlock, 19 * PagesPerBlock);
        WriteLdlb(12, loaderStartBlock * PagesPerBlock, loaderPageCount, 16 * PagesPerBlock, 19 * PagesPerBlock);
    }

    private void WriteNcb(uint block)
    {
        EraseBlockDirect(block);
        Span<byte> page = stackalloc byte[PageDataSize];
        Span<byte> meta = stackalloc byte[PageSpareSize];
        page.Fill(0xFF);
        meta.Fill(0xFF);

        BinaryPrimitives.WriteUInt32LittleEndian(page[0..], 0x504D5453u); // "STMP"
        page[4] = 0x10; page[5] = 0x0C; page[6] = 0x14; page[7] = 0x06;  // Timing
        BinaryPrimitives.WriteUInt32LittleEndian(page[8..], 0x800u);     // DataPageSize
        BinaryPrimitives.WriteUInt32LittleEndian(page[12..], 0x840u);    // TotalPageSize
        BinaryPrimitives.WriteUInt32LittleEndian(page[16..], 0x40u);     // SectorsPerBlock
        BinaryPrimitives.WriteUInt32LittleEndian(page[20..], 0u);        // SectorInPageMask
        BinaryPrimitives.WriteUInt32LittleEndian(page[24..], 0u);        // SectorToPageShift
        BinaryPrimitives.WriteUInt32LittleEndian(page[28..], 1u);        // NumberOfNANDs
        BinaryPrimitives.WriteUInt32LittleEndian(page[44..], 0x2042434Eu); // "NCB "
        BinaryPrimitives.WriteUInt32LittleEndian(page[48..], 2u);        // NumRowBytes
        BinaryPrimitives.WriteUInt32LittleEndian(page[52..], 2u);        // NumColumnBytes
        BinaryPrimitives.WriteUInt32LittleEndian(page[56..], 1u);        // TotalInternalDie
        BinaryPrimitives.WriteUInt32LittleEndian(page[60..], 1u);        // InternalPlanesPerDie
        BinaryPrimitives.WriteUInt32LittleEndian(page[64..], 2u);        // CellType
        BinaryPrimitives.WriteUInt32LittleEndian(page[68..], 0u);        // ECCType (ECC4)
        BinaryPrimitives.WriteUInt32LittleEndian(page[72..], 0x00u);     // Read1stCode
        BinaryPrimitives.WriteUInt32LittleEndian(page[76..], 0x30u);     // Read2ndCode
        BinaryPrimitives.WriteUInt32LittleEndian(page[128..], 0x4E494252u); // "RBIN"

        meta[2] = (byte)'B'; meta[3] = (byte)'C'; meta[4] = (byte)'B'; meta[5] = (byte)' ';
        WritePageDirect(block * PagesPerBlock, page, meta);
    }

    private void WriteDbbt(uint block)
    {
        EraseBlockDirect(block);
        Span<byte> page = stackalloc byte[PageDataSize];
        Span<byte> meta = stackalloc byte[PageSpareSize];
        page.Clear();
        meta.Fill(0xFF);

        BinaryPrimitives.WriteUInt32LittleEndian(page[0..], 0x504D5453u);
        BinaryPrimitives.WriteUInt32LittleEndian(page[20..], 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(page[24..], 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(page[28..], 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(page[32..], 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(page[44..], 0x54424244u); // "DBBT"
        BinaryPrimitives.WriteUInt32LittleEndian(page[128..], 0x44494252u); // "RBID"
        meta.Slice(2, 6).Clear();
        WritePageDirect(block * PagesPerBlock, page, meta);
    }

    private void WriteLdlb(uint block, uint fwStartPage, uint fwPages, uint dbbt1Page, uint dbbt2Page)
    {
        EraseBlockDirect(block);
        Span<byte> page = stackalloc byte[PageDataSize];
        Span<byte> meta = stackalloc byte[PageSpareSize];
        page.Fill(0xFF);
        meta.Fill(0xFF);

        BinaryPrimitives.WriteUInt32LittleEndian(page[0..], 0x504D5453u);
        BinaryPrimitives.WriteUInt16LittleEndian(page[4..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(page[6..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(page[8..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(page[44..], 0x424C444Cu); // "LDLB"
        BinaryPrimitives.WriteUInt32LittleEndian(page[48..], 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(page[52..], fwStartPage);
        BinaryPrimitives.WriteUInt32LittleEndian(page[56..], 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(page[60..], fwPages);
        BinaryPrimitives.WriteUInt32LittleEndian(page[64..], 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(page[68..], fwStartPage);
        BinaryPrimitives.WriteUInt32LittleEndian(page[72..], 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(page[76..], fwPages);
        BinaryPrimitives.WriteUInt16LittleEndian(page[80..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(page[82..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(page[84..], 0);
        BinaryPrimitives.WriteUInt32LittleEndian(page[88..], dbbt1Page);
        BinaryPrimitives.WriteUInt32LittleEndian(page[92..], dbbt2Page);
        BinaryPrimitives.WriteUInt32LittleEndian(page[128..], 0x4C494252u); // "RBIL"

        meta[2] = (byte)'B'; meta[3] = (byte)'C'; meta[4] = (byte)'B'; meta[5] = (byte)' ';
        WritePageDirect(block * PagesPerBlock, page, meta);
    }

    public void SaveToFile(string path)
    {
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        bw.Write("EMUGII_NAND1"u8);
        bw.Write(TotalBlocks);
        for (int b = 0; b < TotalBlocks; b++)
        {
            var blk = _blocks[b];
            if (blk is null) continue;
            bw.Write(b);
            ulong pgMask = 0;
            for (int p = 0; p < PagesPerBlock; p++)
            {
                if (_pageProgrammed[b * PagesPerBlock + p]) pgMask |= 1ul << p;
            }
            bw.Write(pgMask);
            bw.Write(blk);
        }
        bw.Write(-1);
    }

    public void LoadFromFile(string path)
    {
        EraseAll();
        using var fs = File.OpenRead(path);
        using var br = new BinaryReader(fs);
        var magic = br.ReadBytes(12);
        if (!magic.AsSpan().SequenceEqual("EMUGII_NAND1"u8))
        {
            throw new InvalidDataException("Unsupported NAND image format.");
        }
        int totalBlocks = br.ReadInt32();
        while (true)
        {
            int b = br.ReadInt32();
            if (b < 0 || b >= totalBlocks || b >= TotalBlocks) break;
            ulong pgMask = br.ReadUInt64();
            byte[] blk = br.ReadBytes(PagesPerBlock * PageTotalSize);
            _blocks[b] = blk;
            for (int p = 0; p < PagesPerBlock; p++)
            {
                _pageProgrammed[b * PagesPerBlock + p] = ((pgMask >> p) & 1ul) != 0;
            }
        }
    }
}
