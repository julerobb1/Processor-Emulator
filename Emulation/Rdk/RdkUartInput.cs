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
        long _promptSteps = -1;
        long _lastPumpStep;
        public const long PromptSettleSteps = 4_000_000;
        public const long PumpIntervalSteps = 40_000;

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

        public static bool AtBusyboxPrompt(string uartSoFar)
        {
            if (uartSoFar.IndexOf("PX013AN RDK-V USERSPACE", StringComparison.Ordinal) < 0)
                return false;
            string norm = uartSoFar.Replace("\r", "");
            if (norm.EndsWith("/ # ", StringComparison.Ordinal)) return true;
            if (norm.EndsWith("/ #\n", StringComparison.Ordinal)) return true;
            if (norm.EndsWith("/ #", StringComparison.Ordinal))
            {
                int i = norm.Length - 3;
                return i == 0 || norm[i - 1] == '\n';
            }
            return false;
        }

        public static bool SawShellPromptLine(string uartSoFar)
        {
            if (uartSoFar.IndexOf("PX013AN RDK-V USERSPACE", StringComparison.Ordinal) < 0)
                return false;
            if (uartSoFar.IndexOf("job control turned off", StringComparison.Ordinal) < 0)
                return false;
            return uartSoFar.Replace("\r", "").IndexOf("\n/ #", StringComparison.Ordinal) >= 0;
        }

        public void ArmAtPrompt(string uartSoFar, long emulationSteps)
        {
            if (_armed) return;
            if (!SawShellPromptLine(uartSoFar))
                return;
            if (_promptSteps < 0)
                _promptSteps = emulationSteps;
            if (emulationSteps - _promptSteps < PromptSettleSteps)
                return;
            _armed = true;
            var fb = RdkFramebuffer.Live;
            if (fb != null)
            {
                fb.SetCounting(false);
                fb.Clear();
                fb.SetCounting(true);
            }
            Pump(emulationSteps);
        }

        public void ForceArm(long emulationSteps)
        {
            if (_armed) return;
            _armed = true;
            _promptSteps = emulationSteps;
            var fb = RdkFramebuffer.Live;
            if (fb != null)
            {
                fb.SetCounting(false);
                fb.Clear();
                fb.SetCounting(true);
            }
        }

        public void Pump(long emulationSteps)
        {
            if (!_armed) return;
            if (emulationSteps - _lastPumpStep < PumpIntervalSteps)
                return;
            _lastPumpStep = emulationSteps;
            if (_stdin && !Console.IsInputRedirected)
            {
                try
                {
                    while (Console.KeyAvailable)
                        _host.Enqueue((byte)Console.ReadKey(intercept: true).KeyChar);
                }
                catch (IOException) { }
            }
            if (_host.Count > 0)
                _mmio.UartRxPush(TtyS0, _host.Dequeue());
        }
    }
}