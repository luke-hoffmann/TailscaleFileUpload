#!/usr/bin/env bash
# Downloads the handwriting fonts gen.py renders with (Google Fonts, SIL OFL / Apache) into fonts/.
set -euo pipefail
cd "$(dirname "$0")"
mkdir -p fonts
families="Caveat|Indie+Flower|Kalam|Patrick+Hand|Shadows+Into+Light|Homemade+Apple|Reenie+Beanie|Gochi+Hand|Architects+Daughter|Rock+Salt|Covered+By+Your+Grace|Just+Another+Hand|Gloria+Hallelujah|Handlee|Coming+Soon|Nothing+You+Could+Do|Dawning+of+a+New+Day|Zeyada|La+Belle+Aurore|Sue+Ellen+Francisco|Waiting+for+the+Sunrise|Schoolbell|Annie+Use+Your+Telescope|Just+Me+Again+Down+Here|Kristi|Nanum+Pen+Script|Nanum+Brush+Script|Mynerve|Delius|Short+Stack|Neucha|Itim|Sriracha|Mali|Gaegu|Hi+Melody|Cedarville+Cursive|Over+the+Rainbow|Loved+by+the+King|Give+You+Glory|The+Girl+Next+Door|Walter+Turncoat|Crafty+Girls|Permanent+Marker|Satisfy|Dancing+Script|Allura|Sacramento|Marck+Script|Pangolin|Swanky+and+Moo+Moo|Calligraffitti|Liu+Jian+Mao+Cao|Klee+One|Edu+SA+Beginner|Edu+VIC+WA+NT+Beginner|Edu+NSW+ACT+Foundation|Edu+QLD+Beginner|Playpen+Sans|Gamja+Flower|Yomogi|Mansalva|Square+Peg|Comforter|Whisper|Bad+Script|Caveat+Brush|Amatic+SC|Patrick+Hand+SC|Fuzzy+Bubbles|Grape+Nuts|Twinkle+Star|Sofadi+One"
i=0
curl -fsS "https://fonts.googleapis.com/css?family=$families" | grep -o 'https://fonts.gstatic.com[^)]*\.ttf' | sort -u |
while read -r url; do i=$((i + 1)); curl -fsS -o "fonts/f$i.ttf" "$url"; done
echo "$(ls fonts | wc -l) fonts in $(pwd)/fonts"
