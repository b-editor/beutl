# Test fixtures

`AVFReaderPixelAspectTests` reads these clips. Each stores 20 H.264 frames of 128×64 at 10 fps, black on the left
half and white on the right, with a keyframe every 5 frames. The content is generated test signal only.

- `anamorphic-wide.mp4`: 2:1 pixels, shown at 256×64.
- `anamorphic-tall.mp4`: 1:2 pixels, shown at 128×128.
- `anamorphic-hdr.mp4`: 2:1 pixels with PQ and BT.2020 tags.
- `anamorphic-rotated.mp4`: `anamorphic-wide.mp4` with a 90° rotation in its track matrix.

```sh
src="nullsrc=s=128x64:r=10,format=yuv420p,geq=lum='if(gte(X,64),235,16)':cb=128:cr=128"
enc() {
  ffmpeg -y -f lavfi -i "$src" -frames:v 20 -vf setsar=$2 -c:v libx264 -pix_fmt yuv420p -crf 10 -threads 1 \
    -x264-params keyint=5$3 $1
}
enc anamorphic-wide.mp4 2/1 ""
enc anamorphic-tall.mp4 1/2 ""
enc anamorphic-hdr.mp4 2/1 ":colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc"
ffmpeg -y -display_rotation 90 -i anamorphic-wide.mp4 -c copy anamorphic-rotated.mp4
```
