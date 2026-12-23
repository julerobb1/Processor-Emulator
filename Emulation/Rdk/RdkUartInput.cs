using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ProcessorEmulator.Emulation.Rdk
{
    // Host -> ttyS0 (UPG UART A @ 0x10406B00) RX queue for headless --uart-in
    // or non-blocking Console stdin when Interactive is true.
    public sealed class RdkUartInput
    {
        const uint TtyS0 = 0x406B00;
        readonly Bcm7xxxMmio _mmio;
        readonly Queue<byte> _host = new();
        readonly bool _stdin;
        bool _armed;

        public RdkUartInput(Bcm7xxxMmio mmio, string? uartIn, bool interactive)
        {
            _mmio = mmio;
            _stdin = interactive;
            if (!string.IsNullOrEmpty(uartIn))
            {
                string s = uartIn.Replace("\\n", "\n");
                if (!s.EndsWith("\n", StringComparison.Ordinal)) s += "\n";
                foreach (byte b in Encoding.UTF8.GetBytes(s)) _host.Enqueue(b);
            }
        }

        public bool HasScript => _host.Count > 0 || _stdin;
        public bool IsArmed => _armed;

        public void ArmAtPrompt(string uartSoFar)
        {
            if (_armed) return;
            if (uartSoFar.IndexOf("/ #", StringComparison.Ordinal) < 0) return;
            _armed = true;
            RdkFramebuffer.Live?.SetCounting(true);
            Pump();
        }

        public void Pump()
        {
            if (!_armed) return;
            if (_stdin && !Console.IsInputRedirected)
            {
                try
                {
                    while (Console.KeyAvailable)
                        _host.Enqueue((byte)Console.ReadKey(intercept: true).KeyChar);
                }
                catch (IOException) { }
            }
            while (_host.Count > 0)
                _mmio.UartRxPush(TtyS0, _host.Dequeue());
        }
    }
}