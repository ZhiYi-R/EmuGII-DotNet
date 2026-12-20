using System.Collections.Concurrent;
using System.Text;
using EmuGII.Core.Memory;

namespace EmuGII.Core.Peripherals;

/// <summary>
/// STMP3770 Debug UART (ARM PL011) at APBX slot 0x18 (0x8007_0000).
/// Datasheet Chapter 23: 4-byte register stride (no SCT), TX/RX FIFOs, and ICOLL interrupt wiring.
/// </summary>
public sealed class UartDbgController : IMmioDevice
{
    public string Name => "UARTDBG";

    private const uint BitRxRis = 1u << 4;
    private const uint BitTxRis = 1u << 5;

    private readonly IcollController? _icoll;
    private readonly ConcurrentQueue<byte> _rxQueue = new();
    private readonly StringBuilder _logBuffer = new();
    private readonly object _logLock = new();

    private uint _ibrd;
    private uint _fbrd;
    private uint _lcrh;
    private uint _cr;
    private uint _ifls;
    private uint _imsc;
    private uint _ris;

    public event Action<byte>? CharTransmitted;

    public UartDbgController(IcollController? icoll = null)
    {
        _icoll = icoll;
        Reset();
    }

    public void Reset()
    {
        _ibrd = 0;
        _fbrd = 0;
        _lcrh = 0;
        _cr = 0x0300u; // TXE | RXE
        _ifls = 0x12u;
        _imsc = 0;
        _ris = 0;
        while (_rxQueue.TryDequeue(out _)) { }
        SyncIrq();
    }

    public void EnqueueRx(byte b)
    {
        _rxQueue.Enqueue(b);
        _ris |= BitRxRis;
        SyncIrq();
    }

    public string GetLogSnapshot()
    {
        lock (_logLock) return _logBuffer.ToString();
    }

    public void ClearLog()
    {
        lock (_logLock) _logBuffer.Clear();
    }

    private uint CurrentRis()
    {
        uint r = _ris;
        if (!_rxQueue.IsEmpty) r |= BitRxRis;
        return r;
    }

    private void SyncIrq()
    {
        _icoll?.SetIrq(StmpIrq.DebugUart, (CurrentRis() & _imsc) != 0);
    }

    public uint Read32(uint offset)
    {
        switch (offset)
        {
            case 0x00u: // DR
                byte b = _rxQueue.TryDequeue(out byte val) ? val : (byte)0;
                if (_rxQueue.IsEmpty) _ris &= ~BitRxRis;
                SyncIrq();
                return b;
            case 0x04u: return 0u; // RSR/ECR
            case 0x18u: return (1u << 7) | (_rxQueue.IsEmpty ? (1u << 4) : 0u); // FR: TXFE=1, BUSY=0, RXFE
            case 0x24u: return _ibrd;
            case 0x28u: return _fbrd;
            case 0x2Cu: return _lcrh;
            case 0x30u: return _cr;
            case 0x34u: return _ifls;
            case 0x38u: return _imsc;
            case 0x3Cu: return CurrentRis();
            case 0x40u: return CurrentRis() & _imsc;
            default: return 0u;
        }
    }

    public void Write32(uint offset, uint value)
    {
        switch (offset)
        {
            case 0x00u: // DR
            {
                byte c = (byte)(value & 0xFFu);
                lock (_logLock)
                {
                    if (_logBuffer.Length > 256 * 1024) _logBuffer.Remove(0, 64 * 1024);
                    _logBuffer.Append((char)c);
                }
                _ris |= BitTxRis; // TX FIFO becomes empty immediately
                SyncIrq();
                CharTransmitted?.Invoke(c);
                break;
            }
            case 0x24u: _ibrd = value; break;
            case 0x28u: _fbrd = value; break;
            case 0x2Cu: _lcrh = value; break;
            case 0x30u: _cr = value; break;
            case 0x34u: _ifls = value; break;
            case 0x38u:
                _imsc = value;
                SyncIrq();
                break;
            case 0x44u: // ICR (Write-1-to-Clear)
                _ris &= ~value;
                SyncIrq();
                break;
        }
    }
}
