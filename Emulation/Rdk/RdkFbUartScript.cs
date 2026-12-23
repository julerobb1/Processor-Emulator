using System;

namespace ProcessorEmulator.Emulation.Rdk
{
    public static class RdkFbUartScript
    {
        // busybox dd seek = byte offset / bs; phys 0x04000000 / 4096 = 16384.
        public const uint MemDdBlockSize = 4096;
        public const uint MemDdSeekBlocks = RdkFramebuffer.DefaultPhys / MemDdBlockSize;
        public const uint MemDdBlockCount = 64;

        public static string DefaultMemFill =>
            "BB=/bin/busybox.nosuid; [ -e /dev/mem ] || $BB mknod /dev/mem c 1 1; [ -e /dev/urandom ] || $BB mknod /dev/urandom c 1 9; " +
            "$BB dd if=/dev/urandom of=/dev/mem bs=" + MemDdBlockSize + " count=" + MemDdBlockCount + " seek=" + MemDdSeekBlocks +
            " && echo PX013_FB_DONE\n";
    }
}