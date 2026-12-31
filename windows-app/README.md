# TayCam Windows (Etapas 3–4)

Programa desktop que conecta no iPhone (Wi-Fi ou USB), mostra o preview,
sincroniza todos os controles da câmera, toca o áudio do microfone
localmente e entrega o vídeo como **câmera virtual "TayCam"** (DirectShow)
para Discord/Zoom/Meet/Chrome/Edge/Teams/OBS — ou, sem registrar nada,
pela **janela de captura limpa** do Modo Zero-Admin. Guia de uso completo:
[../docs/usar-windows.md](../docs/usar-windows.md).

## Projetos

| Projeto | O que é |
|---|---|
| `TayCam.Core` | Protocolo TayCam v1, sessão, descoberta mDNS, cliente usbmuxd, perfis, layout da memória compartilhada + transformação NV12. Sem WPF; roda/testa em qualquer SO. |
| `TayCam.Windows` | App WPF .NET 8 (tema escuro), decoder FFmpeg com hardware, áudio waveOut, bandeja, publicador de frames NV12, registrar/desregistrar a câmera virtual com UAC sob demanda, extração dos nativos embutidos. |
| `TayCam.Tests` | Testes de protocolo (framing, JSONs de `protocol/examples/`, mDNS, plist usbmuxd, perfis) + layout compartilhado/NV12. |
| `virtual-camera/` | Filtro DirectShow C++ próprio (`TayCamVirtualCamera.dll`, CMake/MSVC, runtime estático). Veja [virtual-camera/README.md](virtual-camera/README.md). |
| `build-portable.ps1` | Gera o `TayCam-v0.1.1.exe` portátil único (abaixo). |

## Build portátil (o .exe único)

```powershell
powershell -ExecutionPolicy Bypass -File windows-app\build-portable.ps1
# gera dist\TayCam-v0.1.1.exe + dist\TayCam-v0.1.1.exe.sha256
```

Pré-requisitos: Windows x64, .NET 8 SDK, CMake e Visual Studio/Build Tools
com a carga C++ (o script confere tudo via `vswhere` e explica o que
falta). O script:

1. baixa o **FFmpeg 7.1 LGPL shared win64** pinado do BtbN
   (`n7.1.5-12-g1fdbca85aa`, release `autobuild-2026-07-31-14-10`, URL e
   licença no cabeçalho do script e em
   [../THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md)), com cache em
   `windows-app/build/cache/` e validação SHA-256 contra o
   `checksums.sha256` da própria release — divergência aborta;
2. compila `TayCamVirtualCamera.dll` via CMake (Release x64, `/MT`);
3. roda os testes do `TayCam.Tests`;
4. monta `windows-app/build/native-staging/` (DLLs do FFmpeg + DLL da
   câmera + licença do FFmpeg + `manifest.json` com tamanho/SHA-256);
5. publica `TayCam.Windows` single-file self-contained win-x64 com os
   nativos embutidos como recursos e gera o `.sha256`.

É o mesmo script que o workflow
[`.github/workflows/build-windows-exe.yml`](../.github/workflows/build-windows-exe.yml)
roda no `windows-latest` e publica como artifact. Parâmetros úteis:
`-SkipTests`, `-Clean`, `-OutputDir`, `-CacheDir`, `-FfmpegZipPath`
(usar um zip já baixado, ainda validado pelo hash).

Na primeira execução, o `.exe` portátil extrai o FFmpeg embutido para
`%LOCALAPPDATA%\TayCam\ffmpeg\<versão>\` conferindo o SHA-256 de cada DLL
contra o manifesto embutido (marcador evita reextrair/recalcular nas
vezes seguintes; arquivo faltando/divergente reextrai e reverifica). A
DLL da câmera virtual só é extraída — para
`%ProgramData%\TayCam\VirtualCamera\`, também com hash — quando o usuário
clica em **Registrar Câmera Virtual** e confirma o UAC.

## Câmera virtual e Modo Zero-Admin

- **Registrar Câmera Virtual**: relança o próprio `.exe` elevado
  (`--register-virtual-camera`), copia a DLL embutida para
  `%ProgramData%\TayCam\VirtualCamera\` e chama `DllRegisterServer`
  (COM `InprocServer32` + categoria de captura DirectShow, nome "TayCam",
  CLSID `{A122330F-26AD-472E-AA99-F0A54699F7D5}`). UAC recusado é
  mensagem clara, sem alterar nada.
- **Status real na UI**: *Registrada* / *Não registrada* / *Requer reparo*,
  conferindo `HKCR\CLSID\{guid}\InprocServer32`, a existência da DLL e a
  presença na categoria de captura.
- **Publicar vídeo** (toggle): o decoder entrega NV12 (antes da conversão
  BGRA do preview, com rotação/espelhamento aplicados) e o app publica o
  frame mais recente em `Local\TayCam.SharedFrame.v1` (sequence-lock,
  heartbeat; layout em
  [virtual-camera/shared/TayCamSharedFrame.h](virtual-camera/shared/TayCamSharedFrame.h)).
  Sem sinal, os aplicativos veem o quadro de espera
  "TAYCAM / AGUARDANDO IPHONE" gerado pelo filtro.
- **Desregistrar e Limpar Tudo**: elevado, chama `DllUnregisterServer`,
  remove as chaves do CLSID/categoria e apaga
  `%ProgramData%\TayCam\VirtualCamera\`.
- **Modo Zero-Admin**: janela de captura limpa sem bordas para capturar no
  OBS/compartilhar no Discord; não toca o registro nem pede administrador.

### Spout2: decisão

**Não incluído na v0.1.1.** O Spout2 (BSD) exigiria embutir/compilar uma
DLL nativa DirectX adicional e, no OBS, um plugin de terceiros
(Spout2 Capture) instalado pelo usuário — ou seja, não funcionaria "de
fábrica" justamente no aplicativo onde faria diferença, e não ajuda em
Discord/Zoom/Meet/navegador (que usam câmera DirectShow). A janela limpa
do Modo Zero-Admin já cobre OBS/Discord sem registro e sem plugin, e a
câmera virtual cobre o resto. Se um dia houver demanda de latência
mínima no OBS, o Spout2 pode entrar como saída opcional — sem botão morto
enquanto isso.

## Compilar e rodar (desenvolvimento)

Pré-requisitos: .NET 8 SDK e as **DLLs nativas do FFmpeg 7.1** (build
*shared* win64). Sem o staging do build portátil, o app procura o FFmpeg
nesta ordem:

1. pasta do executável;
2. FFmpeg embutido extraído em `%LOCALAPPDATA%\TayCam\ffmpeg\<versão>`
   (só existe se o `.exe` portátil já rodou nesta máquina);
3. `%LOCALAPPDATA%\TayCam\ffmpeg`;
4. variável de ambiente `TAYCAM_FFMPEG_DIR`.

Sem FFmpeg o app abre e conecta, mas avisa na tela que falta o decoder.
Sem a DLL embutida, **Registrar Câmera Virtual** explica que é build de
desenvolvimento (ou usa uma `TayCamVirtualCamera.dll` ao lado do
executável, se você compilou a `virtual-camera/` manualmente).

```powershell
dotnet build windows-app/TayCam.Windows -c Release
dotnet run --project windows-app/TayCam.Windows -c Release
# testes (qualquer SO):
dotnet run --project windows-app/TayCam.Tests
```

## Uso

1. Abra o TayCam no iPhone e anote o código de 6 dígitos (ou o QR).
2. **Wi-Fi**: clique em *Procurar* (mDNS `_taycam._tcp`), ou digite o IP,
   ou cole o conteúdo do QR e clique em *Aplicar*. 4K30 estável pede rede
   5 GHz perto do roteador; o aviso de congestionamento oferece reduzir o
   bitrate em 25% com um clique.
3. **USB**: instale o app oficial **Dispositivos Apple (Apple Devices)** ou
   o iTunes (é ele que instala o Apple Mobile Device Service/usbmuxd),
   conecte o cabo, desbloqueie o iPhone e toque em *Confiar*. Se o serviço
   não estiver ativo, o app mostra o motivo e o botão *Verificar
   novamente*. USB é o caminho recomendado para 4K60.
4. Digite o código e clique em **Conectar**. Todos os controles do painel
   (lente, resolução/FPS reais do aparelho, codec, bitrate, zoom, foco,
   exposição/ISO, balanço de branco, estabilização, torch, rotação,
   espelhamento, HDR, microfone) sincronizam nos dois sentidos.
5. **Saída**: registre a câmera virtual e escolha "TayCam" no aplicativo
   de destino, ou abra o **Modo Zero-Admin** e capture a janela limpa.
   Passo a passo por aplicativo em
   [../docs/usar-windows.md](../docs/usar-windows.md).

Perfis favoritos ficam em `%LOCALAPPDATA%\TayCam\profiles.json` (presets
*Live 4K60 USB* e *Call 1080p Wi-Fi* incluídos; aplicados com clamp ao que
o iPhone realmente suporta). Preferências em
`%LOCALAPPDATA%\TayCam\settings.json`, logs em
`%LOCALAPPDATA%\TayCam\logs`. Nada sai da rede local: sem telemetria, sem
servidor externo. A câmera virtual é só vídeo nesta versão; o áudio do
microfone do iPhone toca localmente no PC.

## Decodificação

FFmpeg.AutoGen 7.1.1 sobre FFmpeg 7.1, tentando nesta ordem: **D3D11VA**,
**NVDEC/CUDA**, **DXVA2** e por último software. A barra de telemetria
mostra qual caminho está ativo, resolução real, FPS/bitrate recebidos,
latência estimada (RTT/2 do PING/PONG), transporte e frames descartados.
A fila de decode é limitada a 3 frames: atrasou, descarta e pede keyframe
em vez de acumular atraso. Com a câmera virtual registrada e o toggle
ligado, o mesmo frame decodificado também é publicado em NV12 para o
filtro DirectShow, sem fila e sem prejudicar o preview.

Diagnóstico da câmera virtual: o filtro grava
`%LOCALAPPDATA%\TayCam\virtual-camera.log` (formato negociado, allocator,
falhas de entrega). Se o OBS mostrar verde/preto, esse log diz onde parou.
