# TayCam v0.1.0 — Etapas 1 a 4 (protocolo + iOS + IPA + Windows + câmera virtual)

Solução própria, gratuita, open-source (MIT), 100% local, sem marca d'água,
assinatura ou telemetria, para transformar um iPhone em webcam profissional
no Windows aproveitando o hardware real da câmera (incluindo 4K quando o
aparelho e o formato expuserem).

**Esta entrega contém a arquitetura/documentação do protocolo, a Etapa 1
(app iOS), a Etapa 2 (workflow que compila o `.ipa` no GitHub Actions +
guia de instalação gratuita no iPhone), a Etapa 3 (programa Windows:
conexão Wi-Fi/USB, preview com decodificação por hardware, controles
sincronizados, perfis, bandeja e janela de captura limpa) e a Etapa 4
(câmera virtual DirectShow "TayCam" com registro sob demanda/UAC + Modo
Zero-Admin, e o `.exe` portátil único com FFmpeg embutido gerado pelo
`build-portable.ps1` / workflow `build-windows-exe.yml`).** Os workflows
só rodam depois que este monorepo for publicado num repositório GitHub
(veja "Como compilar o IPA" e "Como gerar o EXE portátil" abaixo); a
prova de compilação da DLL DirectShow e do `.exe` é o runner
`windows-latest`, e a de uso real é o PC do usuário.

## Arquitetura exata do monorepo (4 etapas)

```text
taycam-v0.1.0/
├── README.md                          (este arquivo)
├── LICENSE                            (MIT)
├── .gitignore
├── protocol/
│   ├── PROTOCOL.md                    (especificação implementável v1)
│   └── examples/
│       ├── hello-windows.json
│       ├── hello-ios.json
│       ├── command.json
│       ├── state.json
│       ├── video-config.json
│       ├── audio-config.json
│       └── error.json
├── ios-app/                           (Etapa 1 — entregue)
│   ├── project.yml                    (XcodeGen; gera o .xcodeproj)
│   └── TayCam/
│       ├── Info.plist
│       ├── TayCamApp.swift
│       ├── Assets.xcassets/
│       │   ├── AppIcon.appiconset/Contents.json
│       │   └── AccentColor.colorset/Contents.json
│       ├── Models/
│       │   └── ProtocolModels.swift   (STATE, COMMAND, capabilities, configs)
│       ├── Services/
│       │   ├── WireProtocol.swift     (frame binário de 32 bytes, tipos, flags)
│       │   ├── CapabilityDiscovery.swift (lentes/formatos reais do aparelho)
│       │   ├── CameraService.swift    (AVCaptureSession + controles nativos)
│       │   ├── VideoEncoder.swift     (VTCompressionSession, AVCC→Annex B)
│       │   ├── AudioService.swift     (AVAudioEngine → PCM s16le 48 kHz)
│       │   ├── NetworkServer.swift    (NWListener TCP 27016 + Bonjour)
│       │   └── DeviceUtilities.swift  (IP en0, QR Code, relógio host)
│       ├── ViewModels/
│       │   └── AppViewModel.swift     (estado único, handshake, sincronização)
│       └── Views/
│           ├── ContentView.swift      (preview, status, pareamento, Tela Preta)
│           ├── CameraPreviewView.swift
│           └── ControlsView.swift     (todos os controles sincronizados)
├── THIRD-PARTY-NOTICES.md             (FFmpeg LGPL, FFmpeg.AutoGen, .NET)
├── .github/workflows/
│   ├── build-ios-ipa.yml              (Etapa 2: macos-latest + XcodeGen → .ipa unsigned)
│   └── build-windows-exe.yml          (Etapa 4: windows-latest → .exe portátil)
├── docs/
│   ├── instalar-iphone.md             (Etapa 2: Sideloadly/AltStore/SideStore)
│   └── usar-windows.md                (Etapa 4: EXE, registrar câmera, zero-admin)
└── windows-app/                       (Etapas 3–4 — entregues)
    ├── README.md                      (compilar/rodar, câmera virtual, build portátil)
    ├── TayCam.Core/                   (protocolo, sessão, mDNS, usbmuxd, perfis,
    │                                   layout da memória compartilhada; sem WPF)
    ├── TayCam.Windows/                (.NET 8 WPF tema escuro; FFmpeg D3D11VA/
    │                                   NVDEC/DXVA2 + fallback CPU; áudio waveOut;
    │                                   bandeja; janela limpa; publicador NV12;
    │                                   registrar/desregistrar com UAC sob demanda)
    ├── TayCam.Tests/                  (testes de protocolo + layout compartilhado)
    ├── virtual-camera/                (Etapa 4: filtro DirectShow C++ próprio,
    │                                   shared/TayCamSharedFrame.h, CMakeLists.txt)
    └── build-portable.ps1             (Etapa 4: gera o TayCam-v0.1.0.exe único)
```

## Decisões fechadas nesta etapa

| Tema | Decisão |
|---|---|
| Nome / bundle id | TayCam / `com.tayrone.taycam` |
| Transporte | Um único stream TCP multiplexado. Wi-Fi: Windows conecta em `IP-do-iPhone:27016`. USB (Etapa 3): Windows fala com o usbmuxd em `127.0.0.1:27015`, pede Connect à porta 27016 do aparelho e, depois disso, o stream é idêntico. |
| Descoberta | Bonjour/mDNS `_taycam._tcp` (TXT `version`, `device`), IP manual e QR Code `taycam://connect?host=&port=27016&code=`. |
| Pareamento | Código de 6 dígitos exibido no iPhone/QR; o Windows o envia no `HELLO_WINDOWS`. Um cliente por vez. |
| Vídeo | H.264 padrão (SDR BT.709, máxima compatibilidade); HEVC opcional. Annex B, sem B-frames, real-time, bitrate 4–40 Mbps. |
| Áudio | PCM s16le interleaved 48 kHz (canais conforme entrada), desligado por padrão. Simples e sem latência de codec; no Windows ele toca localmente (a câmera virtual da Etapa 4 é só vídeo; microfone virtual fica para uma versão futura). |
| Sincronização | `STATE` completo com `revision` monotônica; `COMMAND` é patch parcial. O iPhone clampa aos valores reais e retransmite o `STATE` completo (sem eco em loop). |
| Rotação/espelhamento | Metadados no `STATE`/`VIDEO_CONFIG` e flags do frame; o Windows aplica na saída, o preview do iOS reflete. |

## Limites honestos

- **Compilação iOS não foi executada aqui** (sem macOS/Xcode neste ambiente).
  A prova real de compilação é a Etapa 2 (GitHub Actions `macos-latest`).
  O código foi escrito para iOS 16+ evitando APIs mais novas sem checagem
  de disponibilidade (ex.: `videoRotationAngle`, que é iOS 17+, não é usado).
- **4K60 depende do modelo do iPhone** e do formato real exposto pelo
  hardware; a UI só oferece o que `AVCaptureDevice.Format` anunciar.
  Sessões longas em 4K60 podem sofrer throttling térmico — o app mostra o
  `thermalState` e o modo Tela Preta ajuda a reduzir calor/bateria.
- **HDR**: quando o formato suportar e o usuário ligar, o iPhone codifica
  HEVC Main10 com metadados de cor (best-effort). Discord/Zoom/Meet/OBS e
  navegadores esperam SDR; a conversão HDR→SDR para a câmera virtual é
  responsabilidade das Etapas 3–4. Se o HDR falhar no aparelho, o app volta
  para SDR e o `STATE` reflete o valor real.
- **Wi-Fi**: 4K30 estável pede rede local 5 GHz boa; 4K60 é recomendado via
  USB (Etapa 3). O protocolo descarta P-frames sob congestionamento e força
  IDR em vez de acumular latência.
- **Sideload gratuito**: o IPA do workflow é unsigned e é re-assinado com
  Apple ID gratuito na instalação; a assinatura expira a cada 7 dias e o
  SideStore renova no próprio iPhone, sem PC toda semana. Passo a passo e
  limites em [docs/instalar-iphone.md](docs/instalar-iphone.md).
- Sem ícone binário nesta etapa: `AppIcon.appiconset/Contents.json` é válido
  e o app compila com ícone padrão até uma arte ser aprovada.

## Como compilar o IPA (Etapa 2)

1. Publique **o conteúdo de dentro de `taycam-v0.1.0/`** na raiz de um
   repositório GitHub (o `.github/` precisa ficar na raiz do repo).
2. Na aba **Actions**, rode **Build iOS IPA** (ou faça push para `main`
   mexendo em `ios-app/`). O job `macos-latest` instala o XcodeGen, gera o
   projeto a partir de `ios-app/project.yml`, compila Release `iphoneos`
   arm64 sem assinatura e publica o artifact `TayCam-ipa-v0.1.0`
   (ZIP com `TayCam-v0.1.0-unsigned.ipa` + `.sha256`, retenção de 14 dias).
   Em caso de falha, o artifact `xcodebuild-log` traz o log completo.
3. Instale no iPhone seguindo [docs/instalar-iphone.md](docs/instalar-iphone.md)
   (Modo Desenvolvedor, Sideloadly/AltStore/SideStore, confiar no
   certificado, renovação a cada 7 dias).

## Ordem de teste (depois de instalar o .ipa)

1. Instalar o .ipa (docs/instalar-iphone.md), ativar Modo Desenvolvedor e confiar
   no certificado.
2. Abrir o TayCam, conceder câmera/microfone/rede local.
3. Conferir preview, lentes e resoluções/FPS listados (devem bater com o
   modelo do iPhone; 4K/60 só se o hardware expuser).
4. Conferir IP local, código de pareamento e QR Code na tela.
5. Testar controles locais: lente, resolução, FPS, zoom, foco, exposição,
   balanço de branco, estabilização, torch, rotação, espelhamento, mic.
6. Testar Tela Preta (toque para sair) e indicadores de bateria/térmica.
7. Conexão com o Windows (Etapa 3): compilar/rodar conforme
   [windows-app/README.md](windows-app/README.md), conectar por Wi-Fi
   (mDNS/IP/QR) ou USB e conferir preview, telemetria e sincronização
   bidirecional de todos os controles.
8. Câmera virtual (Etapa 4): rodar o `TayCam-v0.1.0.exe` portátil,
   registrar a câmera (UAC), escolher "TayCam" no Discord/OBS e conferir
   imagem, quadro de espera ao desconectar, Modo Zero-Admin e
   desregistrar/limpar — passo a passo em
   [docs/usar-windows.md](docs/usar-windows.md).

## Etapas 3–4 (Windows) — o que foi provado aqui

- `TayCam.Core` + `TayCam.Tests`: **40/40 testes passaram** neste Linux
  (framing de 32 bytes, JSONs de `protocol/examples/`, parser mDNS, plist
  usbmuxd, perfis com clamp, offsets/magic/capacidade do layout de memória
  compartilhada e rotação/espelhamento NV12) com o SDK .NET 8.0.428.
- `TayCam.Windows` **compilou** em Release com `EnableWindowsTargeting`
  (WPF cross-compile), 0 warnings e 0 erros — inclusive com a pasta de
  staging de nativos presente, conferindo os nomes dos recursos embutidos.
- A lógica C++ do leitor de memória compartilhada (cópia consistente,
  escala bilinear com barras, conversão NV12→RGB32, quadro de espera) foi
  compilada e testada neste Linux com um stub de `windows.h`; a DLL
  DirectShow completa (COM/registro) só compila com MSVC — a prova é o
  workflow `build-windows-exe.yml` no `windows-latest` e, depois, o uso
  real no PC (registrar, escolher "TayCam" no Discord/OBS etc.).
- Detalhes em [windows-app/README.md](windows-app/README.md),
  [windows-app/virtual-camera/README.md](windows-app/virtual-camera/README.md)
  e [docs/usar-windows.md](docs/usar-windows.md).

## Como gerar o EXE portátil (Etapa 4)

1. No GitHub: aba **Actions** → **Build Windows EXE** (ou push para `main`
   mexendo em `windows-app/`). O job `windows-latest` roda
   `windows-app/build-portable.ps1` e publica o artifact
   `TayCam-windows-v0.1.0` (`TayCam-v0.1.0.exe` + `.sha256`, retenção de
   14 dias); em falha, o artifact `build-windows-log` traz o log.
2. Ou no próprio PC (Windows + .NET 8 SDK + CMake + Visual Studio/Build
   Tools com C++): `powershell -ExecutionPolicy Bypass -File windows-app\build-portable.ps1`
   gera `dist/TayCam-v0.1.0.exe`. O script baixa o FFmpeg 7.1 LGPL
   pinado do BtbN validando o SHA-256 da release, compila a DLL da câmera
   virtual, roda os testes e embute tudo no executável único.
3. Uso (registrar a câmera, zero-admin, problemas comuns):
   [docs/usar-windows.md](docs/usar-windows.md).
