using System;

namespace ProcessorEmulator.Emulation.Rdk
{
    public static class RdkFbUartScript
    {
        // Seek is byte offset / bs; phys 0x02400000 / 4096 = 23552.
        public static string DefaultMemFill =>
            "BB=/bin/busybox.nosuid; [ -e /dev/mem ] || $BB mknod /dev/mem c 1 1; [ -e /dev/urandom ] || $BB mknod /dev/urandom c 1 9; " +
            "$BB dd if=/dev/urandom of=/dev/mem bs=4096 count=64 seek=23552 && echo PX013_FB_DONE\n";
    }
}