using System.Net;
using System.Net.Sockets;
using System.Text;

namespace EmuGII.Core.Debug;

/// <summary>
/// Lightweight GDB Remote Serial Protocol (RSP) server for debugging ExistOS rom.elf and sys.elf
/// with arm-none-eabi-gdb (`target remote :1234`).
/// </summary>
public sealed class GdbRspServer : IDisposable
{
    private readonly Hp39Machine _machine;
    private readonly object _machineLock;
    private readonly HashSet<uint> _breakpoints = [];
    private TcpListener? _listener;
    private NetworkStream? _activeStream;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public int Port { get; private set; }
    public bool IsListening => _listener is not null;
    public bool IsClientConnected { get; private set; }
    public bool IsPausedByDebugger { get; set; }

    public GdbRspServer(Hp39Machine machine, object machineLock)
    {
        _machine = machine;
        _machineLock = machineLock;
    }

    public void Start(int port = 1234)
    {
        if (_listener is not null) return;
        Port = port;
        _cts = new CancellationTokenSource();
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();

        _machine.Cpu.BreakpointCheck = pc =>
        {
            if (_breakpoints.Count == 0) return false;
            lock (_breakpoints)
            {
                if (_breakpoints.Contains(pc))
                {
                    IsPausedByDebugger = true;
                    NotifyStopAsync();
                    return true;
                }
            }
            return false;
        };

        _loopTask = Task.Run(() => AcceptLoop(_cts.Token));
    }

    public void Stop()
    {
        _cts?.Cancel();
        _listener?.Stop();
        _listener = null;
        _machine.Cpu.BreakpointCheck = null;
        IsClientConnected = false;
        IsPausedByDebugger = false;
    }

    private async Task AcceptLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(ct);
                client.NoDelay = true;
                IsClientConnected = true;
                IsPausedByDebugger = true;
                await HandleClient(client, ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { /* client disconnected */ }
            finally
            {
                IsClientConnected = false;
            }
        }
    }

    private async Task HandleClient(TcpClient client, CancellationToken ct)
    {
        using var stream = client.GetStream();
        _activeStream = stream;
        try
        {
            await HandleClientStream(client, stream, ct);
        }
        finally
        {
            if (ReferenceEquals(_activeStream, stream)) _activeStream = null;
        }
    }

    private void NotifyStopAsync()
    {
        var s = _activeStream;
        if (s is null) return;
        _ = Task.Run(async () =>
        {
            try { await SendPacket(s, "S05", CancellationToken.None); } catch { }
        });
    }

    private async Task HandleClientStream(TcpClient client, NetworkStream stream, CancellationToken ct)
    {
        var buf = new byte[4096];
        var pkt = new StringBuilder();
        bool inPacket = false;
        int checksumBytes = 0;

        while (!ct.IsCancellationRequested && client.Connected)
        {
            int n = await stream.ReadAsync(buf, ct);
            if (n <= 0) break;

            for (int i = 0; i < n; i++)
            {
                byte b = buf[i];
                if (b == 0x03) // Ctrl-C interrupt
                {
                    IsPausedByDebugger = true;
                    await SendPacket(stream, "S05", ct);
                    continue;
                }
                if (!inPacket)
                {
                    if (b == (byte)'$')
                    {
                        inPacket = true;
                        checksumBytes = 0;
                        pkt.Clear();
                    }
                    continue;
                }

                if (checksumBytes > 0)
                {
                    checksumBytes--;
                    if (checksumBytes == 0)
                    {
                        inPacket = false;
                        await stream.WriteAsync("+"u8.ToArray(), ct);
                        string? reply = ProcessCommand(pkt.ToString());
                        if (reply is not null)
                        {
                            await SendPacket(stream, reply, ct);
                        }
                    }
                    continue;
                }

                if (b == (byte)'#')
                {
                    checksumBytes = 2;
                }
                else
                {
                    pkt.Append((char)b);
                }
            }
        }
    }

    private string? ProcessCommand(string cmd)
    {
        if (cmd.Length == 0) return "";
        lock (_machineLock)
        {
            switch (cmd[0])
            {
                case '?':
                    return "S05";

                case 'g': // Read ARM32 core registers (R0..R15, 8x96-bit FPA dummy, CPSR)
                {
                    var sb = new StringBuilder(256);
                    for (int r = 0; r < 16; r++) AppendLe32(sb, _machine.Cpu.GetReg(r));
                    // Standard arm-none-eabi-gdb expects 16 GPRs (64B) or 26 regs; sending R0..R15 + 8*12B FPA + FPS + CPSR
                    for (int f = 0; f < 8; f++) sb.Append("000000000000000000000000");
                    AppendLe32(sb, 0u); // FPS
                    AppendLe32(sb, _machine.Cpu.Cpsr);
                    return sb.ToString();
                }

                case 'p': // Read single register
                {
                    int reg = Convert.ToInt32(cmd[1..], 16);
                    uint val = reg < 16 ? _machine.Cpu.GetReg(reg) : (reg == 25 ? _machine.Cpu.Cpsr : 0u);
                    var sb = new StringBuilder(8);
                    AppendLe32(sb, val);
                    return sb.ToString();
                }

                case 'P': // Write single register
                {
                    var parts = cmd[1..].Split('=');
                    if (parts.Length == 2)
                    {
                        int reg = Convert.ToInt32(parts[0], 16);
                        uint val = ReadLe32Hex(parts[1]);
                        if (reg < 16) _machine.Cpu.SetReg(reg, val);
                        else if (reg == 25) _machine.Cpu.Cpsr = val;
                    }
                    return "OK";
                }

                case 'm': // Read memory (MMU-aware)
                {
                    var parts = cmd[1..].Split(',');
                    uint addr = Convert.ToUInt32(parts[0], 16);
                    int len = Convert.ToInt32(parts[1], 16);
                    var sb = new StringBuilder(len * 2);
                    for (int i = 0; i < len; i++)
                    {
                        uint va = addr + (uint)i;
                        byte b = 0;
                        if (_machine.Cpu.Mmu.TryTranslateDebug(va, out uint pa))
                        {
                            _machine.Bus.TryReadPhys8(pa, out b);
                        }
                        sb.Append(b.ToString("x2"));
                    }
                    return sb.ToString();
                }

                case 'M': // Write memory
                {
                    var colon = cmd[1..].Split(':');
                    var parts = colon[0].Split(',');
                    uint addr = Convert.ToUInt32(parts[0], 16);
                    string hex = colon[1];
                    for (int i = 0; i + 1 < hex.Length; i += 2)
                    {
                        byte b = Convert.ToByte(hex.Substring(i, 2), 16);
                        if (_machine.Cpu.Mmu.TryTranslateDebug(addr + (uint)(i / 2), out uint pa))
                        {
                            _machine.Bus.TryWritePhys8(pa, b);
                        }
                    }
                    return "OK";
                }

                case 's': // Single step
                    _machine.Cpu.Step();
                    return "S05";

                case 'c': // Continue
                    IsPausedByDebugger = false;
                    return null;

                case 'Z': // Insert breakpoint
                {
                    var parts = cmd[1..].Split(',');
                    if (parts.Length >= 2 && (parts[0] == "0" || parts[0] == "1"))
                    {
                        uint addr = Convert.ToUInt32(parts[1], 16);
                        lock (_breakpoints) _breakpoints.Add(addr);
                        return "OK";
                    }
                    return "";
                }

                case 'z': // Remove breakpoint
                {
                    var parts = cmd[1..].Split(',');
                    if (parts.Length >= 2 && (parts[0] == "0" || parts[0] == "1"))
                    {
                        uint addr = Convert.ToUInt32(parts[1], 16);
                        lock (_breakpoints) _breakpoints.Remove(addr);
                        return "OK";
                    }
                    return "";
                }

                case 'H':
                    return "OK";

                case 'q':
                    if (cmd.StartsWith("qSupported")) return "PacketSize=1000";
                    if (cmd.StartsWith("qAttached")) return "1";
                    if (cmd.StartsWith("qC")) return "QC1";
                    return "";

                default:
                    return "";
            }
        }
    }

    private static void AppendLe32(StringBuilder sb, uint v)
    {
        sb.Append((v & 0xFF).ToString("x2"));
        sb.Append(((v >> 8) & 0xFF).ToString("x2"));
        sb.Append(((v >> 16) & 0xFF).ToString("x2"));
        sb.Append(((v >> 24) & 0xFF).ToString("x2"));
    }

    private static uint ReadLe32Hex(string hex)
    {
        uint v = 0;
        for (int i = 0; i < 4 && i * 2 + 1 < hex.Length; i++)
        {
            v |= (uint)Convert.ToByte(hex.Substring(i * 2, 2), 16) << (i * 8);
        }
        return v;
    }

    private static async Task SendPacket(NetworkStream stream, string payload, CancellationToken ct)
    {
        int sum = 0;
        for (int i = 0; i < payload.Length; i++) sum = (sum + payload[i]) & 0xFF;
        string framed = $"${payload}#{sum:x2}";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(framed), ct);
    }

    public void Dispose()
    {
        Stop();
        _cts?.Dispose();
    }
}
