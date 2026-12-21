#!/usr/bin/env bash
# Build the bundled FFmpeg LGPL shared libraries from unmodified corresponding source.
# Run in unpacked FFmpeg source (0fdbea2f6333392a917d3e8b54635cfdc1174a00).
# Requirements: Git Bash/MSYS2, GNU make 4.4.1, NASM 3.02,
# LLVM-MinGW UCRT 20261215 (x86_64-w64-mingw32-* on PATH).
set -euo pipefail
test -f configure && test -f COPYING.LGPLv3
./configure --prefix=install --target-os=mingw32 --arch=x86_64 \
  --enable-cross-compile --cross-prefix=x86_64-w64-mingw32- \
  --cc=x86_64-w64-mingw32-clang --cxx=x86_64-w64-mingw32-clang++ \
  --enable-shared --disable-static --disable-autodetect --disable-everything \
  --disable-programs --disable-doc --disable-avdevice --disable-avfilter \
  --disable-avformat --disable-network --enable-avcodec --enable-avutil \
  --enable-swscale --enable-swresample --enable-decoder=h264 --enable-parser=h264 \
  --enable-hwaccel=h264_d3d11va,h264_d3d11va2 --enable-d3d11va --enable-dxva2 \
  --enable-version3 --disable-debug
make -j"${JOBS:-6}"
make install
