/* Build: mipsel-linux-gnu-gcc -static -mips32r2 -EL -O2 -o fbmemtest.mips px013-fbmemtest.c
 * Runtime-only guest helper: urandom -> /dev/mem at 0x04000000 (64 KiB). */
#include <fcntl.h>
#include <stdint.h>
#include <unistd.h>

int main(void) {
  const uint32_t phys = 0x04000000u;
  const int total = 64 * 4096;
  int rnd = open("/dev/urandom", O_RDONLY);
  int mem = open("/dev/mem", O_RDWR);
  char buf[8192];
  int left = total;
  if (rnd < 0 || mem < 0)
    return 1;
  if (lseek(mem, (off_t)phys, SEEK_SET) < 0)
    return 1;
  while (left > 0) {
    int chunk = left > (int)sizeof(buf) ? (int)sizeof(buf) : left;
    ssize_t n = read(rnd, buf, chunk);
    if (n <= 0)
      break;
    if (write(mem, buf, (size_t)n) != n)
      return 1;
    left -= (int)n;
  }
  write(1, "PX013_FB_DONE\n", 14);
  return 0;
}