#!/bin/sh
set -e
cd "$(dirname "$0")/.."
shots=$(mktemp -d)
PEEKBUS_SHOTS=$shots PEEKBUS_SHOTS_SCALE=2 dotnet run --project tests/Peekbus.UiTests -c Release -- -class Peekbus.UiTests.ScreenTests -class Peekbus.UiTests.BulkEditTests -class Peekbus.UiTests.RabbitScreenTests

web() {
  ffmpeg -v error -y -i "$shots/$1.png" -vf "$2" "$shots/web.png"
  cwebp -quiet -q 84 -sharp_yuv "$shots/web.png" -o "site/static/img/$3.webp"
}

for theme in light dark; do
  case $theme in light) name=Light ;; dark) name=Dark ;; esac
  web 2-workbench-$theme scale=2240:-1:flags=lanczos workbench-$theme
  web 2-workbench-$theme crop=1448:660:602:180 find-$theme
  web 2-workbench-$theme crop=828:1260:2052:180 message-$theme
  web bulk-2-set-$name-1440 crop=1448:660:602:500 fix-$theme
  web bulk-3-review-$name-1440 scale=2240:-1:flags=lanczos resend-$theme
  web bulk-3-review-$name-1440 crop=828:1160:2052:180 review-$theme
  web r12-resend-$theme-1440 scale=2240:-1:flags=lanczos rabbit-$theme
  web r12-resend-$theme-1440 crop=2280:1000:600:96 rabbit-close-$theme
  web r12-resend-$theme-1440 crop=828:960:2052:96 review-rabbit-$theme
done
rm -r "$shots"
