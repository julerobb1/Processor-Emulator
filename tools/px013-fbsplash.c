/* Build: mipsel-linux-gnu-gcc -static -mips32r2 -EL -O2 -o fbsplash.mips px013-fbsplash.c
 * Runtime-only guest helper: copy /var/splash.bgra into /dev/mem at BCM bmem base. */
#include <fcntl.h>
#include <stdint.h>
#include <unistd.h>

int main(void) {
  const char *path = "/var/splash.bgra";
  const uint32_t phys = 0x04000000u;
  int src = open(path, O_RDONLY);
  int mem = open("/dev/mem", O_RDWR);
  char buf[8192];
  if (src < 0 || mem < 0)
    return 1;
  if (lseek(mem, (off_t)phys, SEEK_SET) < 0)
    return 1;
  for (;;) {
    ssize_t n = read(src, buf, sizeof(buf));
    if (n <= 0)
      break;
    if (write(mem, buf, (size_t)n) != n)
      return 1;
  }
  write(1, "PX013_FB_SPLASH_DONE\n", 22);
  close(src);
  close(mem);
  return 0;
}