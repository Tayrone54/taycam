# Avisos de terceiros (THIRD-PARTY-NOTICES)

O TayCam em si é MIT (veja [LICENSE](LICENSE)). O executável portátil
`TayCam-v0.1.0.exe` embute os componentes abaixo; o app iOS não embute
nenhum deles.

## FFmpeg 7.1 (LGPL) — embutido no .exe portátil

- **O que é**: bibliotecas `avcodec-61.dll`, `avformat-61.dll`,
  `avutil-59.dll`, `swscale-8.dll`, `swresample-5.dll`, `avfilter-10.dll`
  e `avdevice-61.dll`, usadas para decodificar H.264/HEVC (D3D11VA/NVDEC/
  DXVA2/software) e converter frames.
- **Versão/build exata**: `n7.1.5-12-g1fdbca85aa`, variante
  `win64-lgpl-shared-7.1` do projeto
  [BtbN/FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds), release
  `autobuild-2026-07-31-14-10`:
  <https://github.com/BtbN/FFmpeg-Builds/releases/download/autobuild-2026-07-31-14-10/ffmpeg-n7.1.5-12-g1fdbca85aa-win64-lgpl-shared-7.1.zip>
  (o `windows-app/build-portable.ps1` valida o SHA-256 contra o
  `checksums.sha256` dessa release antes de embutir).
- **Licença**: GNU Lesser General Public License (LGPL), versão 2.1 ou
  posterior, conforme a configuração dessa build (sem `--enable-gpl` e sem
  `--enable-nonfree`; bibliotecas apenas-GPL como libx264/libx265 **não**
  estão incluídas). O texto da licença que acompanha o pacote do BtbN é
  embutido junto e extraído como `FFMPEG-LICENSE.txt` ao lado das DLLs em
  `%LOCALAPPDATA%\TayCam\ffmpeg\<versão>\`.
- **Código-fonte correspondente**: o FFmpeg é software livre; o fonte da
  branch `release/7.1` está em <https://ffmpeg.org/download.html> e
  <https://git.ffmpeg.org/ffmpeg.git> (build a partir do commit
  `1fdbca85aa`, 12 commits após a tag `n7.1.5`). Os scripts de build e as
  versões exatas das bibliotecas externas incluídas estão no repositório
  BtbN/FFmpeg-Builds, na release acima.
- **Relink**: as DLLs são carregadas dinamicamente de
  `%LOCALAPPDATA%\TayCam\ffmpeg\<versão>\` (ou da pasta do executável /
  `TAYCAM_FFMPEG_DIR`, nessa ordem de procura inversa: pasta do .exe
  primeiro). Você pode substituí-las por outra build shared do FFmpeg 7.1
  com os mesmos nomes/majors (`avcodec-61` etc.) sem recompilar o TayCam.
- FFmpeg é marca dos seus desenvolvedores; este projeto não é afiliado ao
  FFmpeg nem ao BtbN.

## FFmpeg.AutoGen 7.1.1 (MIT)

Bindings .NET gerados para as APIs do FFmpeg 7.1, via NuGet
(`FFmpeg.AutoGen` 7.1.1), licença MIT.
Fonte: <https://github.com/Ruslan-B/FFmpeg.AutoGen>.

## .NET 8 / WPF / Windows Forms (MIT)

O executável portátil é self-contained e inclui o runtime do .NET 8
(incluindo WPF e o `NotifyIcon` do Windows Forms), licença MIT.
Fonte: <https://github.com/dotnet/runtime> e
<https://github.com/dotnet/wpf>.
`System.ServiceProcess.ServiceController` 8.0.1 (NuGet, MIT) é usado só
para verificar o serviço USB da Apple.

## DirectShow / Windows SDK (Microsoft)

O filtro de câmera virtual (`windows-app/virtual-camera/`) é código
próprio deste repositório (MIT), compilado contra os headers e bibliotecas
de importação do Windows SDK (`dshow.h`, `strmiids.lib` etc.), que são da
Microsoft e não são redistribuídos aqui — a DLL resultante só referencia
APIs do sistema operacional.

## O que NÃO está incluído

- **Spout2**: avaliado e não incluído na v0.1.0 (decisão e motivo em
  [windows-app/README.md](windows-app/README.md#spout2-decisão)). Nenhum
  código do Spout faz parte do TayCam.
- Nenhum SDK proprietário de câmera virtual, nenhum driver de kernel,
  nenhuma biblioteca de telemetria/analytics.
