# HollowPixelizer

Hollow Knight를 픽셀 아트처럼 보이게 하는 모드예요. 그림을 따로 그려 넣지 않고, 화면과 게임 자체의 그림을 실시간으로 도트로 바꿔요.
A Hollow Knight mod that turns the whole game into pixel art, live, from the game's own pictures.

## 설치 / Install

1. Lumafly나 Scarab에서 HollowPixelizer를 찾아 설치해요. Install HollowPixelizer from Lumafly or Scarab.
2. 직접 설치할 때는 Modding API를 깔고, zip을 `Hollow Knight/hollow_knight_Data/Managed/Mods/HollowPixelizer/` 폴더에 풀어요. By hand: install the Modding API, then unzip into `hollow_knight_Data/Managed/Mods/HollowPixelizer/`.
3. 게임을 켜고 세이브를 불러오세요. Start the game and load a save.

## 처음 실행할 때 / First run

이 모드에는 게임의 그림이나 글꼴이 들어 있지 않아요. 대신 처음 실행할 때 **여러분 PC의 게임에서 직접** 만들어요.
The mod ships none of the game's art or fonts: it makes them from your own copy of the game.

- 게임 글꼴의 도트 버전: 게임을 켜면 바로 만들어져요(수십 초, `Fonts/px_*`). Pixel fonts: made right after start-up.
- UI 그림(부적, 지도, HUD, 테두리 등): 세이브를 처음 불러오면 화면 정보를 기록하고, 각 그림이 게임에 처음 나올 때 차례로 만들어요(`UiArt/`). 지도·사냥꾼 일지처럼 나중에 열리는 화면은 처음 열었을 때 만들어져요. UI art: made as each UI texture first appears.
- 캐릭터(기사, 적) 도트 그림: 캐릭터가 처음 화면에 나올 때 몇 초 안에 만들어져요(저장하지 않음). Characters: redrawn in memory when they first appear.
- 파티클(포자, 먼지, 빛 알갱이, 불꽃): 흐릿한 원 대신 또렷한 도트 점으로 바뀌어요. 안개처럼 큰 파티클은 그대로 둬요(설정의 "Pixel particles"). Particles: spores, dust, motes and sparks become crisp dots; big fog stays soft.
- 둥근 빛(등불, 빛 방울): 흐릿한 빛 대신 몇 단계의 또렷한 빛 고리로 다시 그려요. 방 전체를 비추는 큰 빛은 그대로 둬요(설정의 "Pixel glows"). Glows: round lights redrawn as a few hard-edged rings; room-wide light stays soft.

만드는 동안에는 원래 그림으로 보이다가 완성되면 바뀌어요.

## 설정과 키 / Settings and keys

설정 → MODS → HollowPixelizer 에는 자주 쓰는 11가지만 있어요. Options → Mods → HollowPixelizer has the 11 everyday settings:

| 항목 Item | 선택지 Choices |
|---|---|
| Pixel art | 켜기/끄기 On/Off |
| Pixel size | x2 x3 x4 x6 x8 x12 |
| Pixelate HUD | HUD도 픽셀로 On/Off |
| Camera | Free / Snap(카메라·배경 격자 맞춤) / Snap + smooth(부드러운 스크롤) |
| Redraw | Off / Characters / Characters + effects(포자·불꽃·빛 번짐까지) |
| Light steps | 끔 / 띠 / 띠+점무늬 Off / Bands / Bands + dither |
| Palette | 끔 / 32 / 24 / 16색 |
| Palette mode | Room(방 색만) / Room + learn(나중에 나온 색도 배움) / Fixed + room(고정 강조색 8 + 방 색) / Fixed + room + learn(기본) |
| CRT | Off / Light / Strong: 옛날 TV처럼 점이 옆으로 번지고(점무늬가 중간색으로 섞임), 주사선과 RGB 줄무늬 |
| CRT shape | Flat / Slight curve / Round: CRT를 켰을 때 화면 휘어짐과 가장자리 어둡게(비네트) |
| Menus and text | Original / Finer than world / Same as world (UI 그림과 글자를 함께) |

| 키 Key | 기능 |
|---|---|
| Ctrl+1 | 픽셀 아트 켜기/끄기 Pixel art on/off |
| Ctrl+2 | 방식(선명+외곽선+안정 / 선명 / 평균) Method |
| Ctrl+3 | 픽셀 크기 x2 x3 x4 x6 x8 x12 Pixel size |
| Ctrl+4 | HUD도 함께 픽셀로 Pixelate HUD |
| Ctrl+5 | 배경 층 격자 맞추기 Snap background |
| Ctrl+6 | 캐릭터 도트 그림 Pixel characters |
| Ctrl+7 | 빛 단계(끔 / 띠 / 띠+점무늬) Light steps |
| Ctrl+8 | 색 제한(끔 / 32 / 24 / 16색) Palette |
| Ctrl+9 | 그림 다시 읽기 Reload art |
| Ctrl+0 | 부드러운 스크롤 Smooth scroll |

키보드 윗줄 숫자키를 써서 숫자패드가 없는 키보드에서도 쓸 수 있어요. DebugMod가 쓰는 F키와도 겹치지 않아요. Uses the number row, so tenkeyless keyboards work; no clash with DebugMod's F-keys.

메뉴에서 뺀 항목은 키나 설정 파일(`LocalLow\Team Cherry\Hollow Knight\HollowPixelsMod.GlobalSettings.json`)로 바꿀 수 있어요. Options left out of the menu are in the settings file:
`DominantColor`/`KeepOutlines`/`StableColors`(방식 Method, Ctrl+2), `PixelFontMode` 2 + `FontName`(갈무리 Galmuri7/9/11), `FontPx`(글자 픽셀 크기), `PaletteDither`, `PaletteAccents`(고정 강조색 8개, 16진 색 목록), `PixelScenery`(실험용 배경 다시 그리기), `ExportArt`.

## 직접 그린 그림 넣기 / Hand-drawn art

자동으로 만든 도트 그림 대신 직접 그린 그림을 쓸 수 있어요. Replace any automatic pixel sprite with your own drawing.

1. 설정 파일에서 `"ExportArt": true`로 바꾸고 게임을 조금 하면, 화면에 나온 그림이 `Mods/HollowPixelizer/Overrides/_export/x<크기>/<묶음>/<이름>.png`로 저장돼요. Turn on Export art; drawn sprites are saved there.
2. 고칠 그림을 `Overrides/<묶음>/<이름>.png`로 복사해서 그리세요(PNG 한 칸 = 화면의 큰 픽셀 하나). 묶음은 캐릭터면 그 캐릭터 이름(예: `Knight`), 배경이면 `Scenery`예요. Copy one to `Overrides/<group>/<name>.png` and edit it; one PNG pixel = one big pixel.
3. 게임에서 Ctrl+9를 누르면 바로 바뀌어요. 다른 크기로 그린 그림은 늘이거나 줄여서 맞춰요. Press Ctrl+9 to reload.

내보낸 그림은 여러분 게임에서 만든 것이니 개인용으로만 쓰고, 공유는 직접 그린 그림만 해 주세요. Exported pictures come from your copy of the game: keep them for yourself; share only your own drawings.

## 다른 모드와 함께 / Compatibility

화면을 그리는 방식만 바꾸기 때문에 대부분의 모드와 함께 쓸 수 있어요. 새로 추가된 적이나 그림도 자동으로 도트로 바뀌어요.

## 라이선스 / Credits

- 모드 코드와 셰이더: HollowPixelizer 제작자.
- Galmuri 글꼴: Copyright (c) 2019-2025 Lee Minseo (quiple@quiple.dev), SIL Open Font License 1.1 — `LICENSE-Galmuri.txt`.
- Hollow Knight와 그 그림·글꼴은 Team Cherry의 것이며 이 모드에 포함되어 있지 않아요. Hollow Knight and its art belong to Team Cherry and are not included.
