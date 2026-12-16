#!/usr/bin/env bash
# Spustí aplikaci v Dockeru, naimportuje vygenerované MKV a ověří vytažení titulků a převod skutečným ffmpegem.
set -euo pipefail

url=http://localhost:8080
password="Aa1!$(openssl rand -hex 12)"
work=$(mktemp -d)
mkdir -p "$work/library/Serie"
chmod -R 777 "$work"
trap 'docker logs app | tail -60; docker rm -f app >/dev/null' EXIT

printf '1\n00:00:00,500 --> 00:00:02,000\nAhoj\n' > "$work/sub.srt"
echo font > "$work/font.ttf"
docker run --rm --entrypoint ffmpeg -v "$work:/work" animeplayer -v error \
  -f lavfi -i testsrc=duration=3:size=320x240:rate=10 -f lavfi -i sine=duration=3 -i /work/sub.srt \
  -map 0:v -map 1:a -map 2:s -c:v libx264 -pix_fmt yuv420p10le -c:a flac -c:s ass -metadata:s:s:0 language=cze \
  -attach /work/font.ttf -metadata:s:t mimetype=application/x-truetype-font "/work/library/Serie/[Test] Serie - 01.mkv"

docker run -d --name app -p 8080:8080 -v "$work/library:/library:ro" \
  -e Admin__Email=admin@example.test -e Admin__Password="$password" animeplayer >/dev/null
curl -fsS --retry 20 --retry-delay 2 --retry-all-errors -o /dev/null "$url/"

request() { curl -fsS -b "$work/jar" -c "$work/jar" "$@"; }
token() { request "$url$1" | grep -o '__RequestVerificationToken[^>]*value="[^"]*"' | head -1 | sed 's/.*value="//;s/"//'; }

request -o /dev/null --data-urlencode "Input.Email=admin@example.test" --data-urlencode "Input.Password=$password" \
  --data-urlencode "__RequestVerificationToken=$(token /Identity/Account/Login)" "$url/Identity/Account/Login"
request -o /dev/null --data-urlencode "path=" --data-urlencode "folders=Serie" --data-urlencode "__RequestVerificationToken=$(token /Library)" "$url/Library/Import"

for _ in $(seq 20); do request "$url/allSsubtitles?id=1" | grep -q '"cs"' && break; sleep 1; done
request "$url/subtitles?id=1" | grep -q Ahoj
request "$url/subtitleFonts?id=1" | grep -q ttf

for _ in $(seq 30); do request "$url/Anime/Details/1" | grep -q "anime/1/thumb.jpg" && break; sleep 1; done
request -o "$work/thumb.jpg" "$url/anime/1/thumb.jpg"

request -o /dev/null -X POST -H "RequestVerificationToken: $(token /Anime/Details/1)" "$url/Episode/Convert/1"
for _ in $(seq 60); do request "$url/Episode/ConvertStatus/1" | grep -qE 'done|failed' && break; sleep 1; done
request "$url/Episode/ConvertStatus/1" | grep -q done

request -o "$work/result.mp4" "$url/video?id=1"
docker run --rm --entrypoint ffprobe -v "$work:/work:ro" animeplayer -v error -show_entries stream=codec_name,pix_fmt -of csv=p=0 /work/result.mp4 | tee "$work/codecs"
grep -q 'h264,yuv420p$' "$work/codecs"
grep -q aac "$work/codecs"
echo "OK"
