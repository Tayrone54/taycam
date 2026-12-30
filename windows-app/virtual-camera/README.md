# Câmera virtual TayCam (DirectShow)

Filtro DirectShow de captura **"TayCam"** em C++ 100% próprio (sem
BaseClasses de terceiros): é ele que faz a câmera aparecer no Discord,
Zoom, Meet, Chrome, Edge, Teams e OBS depois que o usuário clica em
**Registrar Câmera Virtual** no TayCam (UAC uma vez).

## Como funciona

```text
iPhone ──TCP──> TayCam.exe ──memória compartilhada──> TayCamVirtualCamera.dll
                (decoder NV12)  Local\TayCam.SharedFrame.v1   (dentro de cada
                                 + evento FrameReady          app consumidor)
```

- Layout do barramento: [shared/TayCamSharedFrame.h](shared/TayCamSharedFrame.h)
  (header de 256 bytes + payload NV12 até 3840×2160, sequence-lock,
  heartbeat QPC). O lado C# espelha em
  `TayCam.Core/VirtualCamera/SharedFrameLayout.cs`; os testes fixam os
  offsets dos dois lados.
- Sem sinal fresco (TayCam fechado, iPhone desconectado, heartbeat > 1 s),
  o filtro entrega um quadro de espera gerado localmente
  ("TAYCAM / AGUARDANDO IPHONE", fonte bitmap 5×7 própria) na cadência do
  fps negociado — o aplicativo consumidor nunca trava esperando.
- Formatos negociáveis reais (`IAMStreamConfig` + `EnumMediaTypes`):
  NV12 e RGB32 em 3840×2160, 2560×1440, 1920×1080 e 1280×720, a 60 e
  30 fps. O frame atual é escalado bilinearmente (preservando o aspecto,
  com barras) e convertido NV12→RGB32 (BT.709) quando o consumidor pede
  RGB32. Nenhum formato é prometido sem ser entregue.
- CLSID fixo: `{A122330F-26AD-472E-AA99-F0A54699F7D5}` (o mesmo no header
  compartilhado e no C#). Registro: COM `InprocServer32`
  (`ThreadingModel=Both`) + categoria `CLSID_VideoInputDeviceCategory`
  via `IFilterMapper2::RegisterFilter`, pin de saída
  `PIN_CATEGORY_CAPTURE`, nome amigável "TayCam".
  `DllUnregisterServer` remove os dois; o app ainda apaga
  `%ProgramData%\TayCam\VirtualCamera\` no "Desregistrar e Limpar Tudo".
- Runtime estático (`/MT`): a DLL roda dentro de outros processos e não
  pode depender do VC++ Redistributable.

## Compilar

Normalmente quem compila é o `windows-app/build-portable.ps1` (embute a
DLL no .exe portátil). Manualmente, no Windows com CMake + MSVC:

```powershell
cmake -S windows-app/virtual-camera -B windows-app/build/virtual-camera -G "Visual Studio 17 2022" -A x64
cmake --build windows-app/build/virtual-camera --config Release
```

A DLL é 64-bit: aplicativos consumidores 32-bit não enxergam a câmera
(limitação normal de filtros DirectShow in-process; os apps citados são
64-bit nas versões atuais).
