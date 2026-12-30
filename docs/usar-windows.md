# Usar o TayCam no Windows

Guia do `TayCam-v0.1.0.exe` portátil: baixar, rodar, registrar a câmera
virtual "TayCam" para Discord/Zoom/Meet/Chrome/Edge/Teams/OBS, ou usar o
Modo Zero-Admin sem registrar nada. Para instalar o app no iPhone, veja
[instalar-iphone.md](instalar-iphone.md).

## 1. Baixar e rodar o EXE

1. Baixe o artifact **TayCam-windows-v0.1.0** na aba **Actions** do
   repositório (workflow *Build Windows EXE*) e extraia o ZIP: dentro vão
   `TayCam-v0.1.0.exe` e `TayCam-v0.1.0.exe.sha256`. (Quem compila em casa
   roda `windows-app/build-portable.ps1` e pega o `.exe` em `dist/`.)
2. Não precisa instalar nada: é um executável único, self-contained, com o
   FFmpeg embutido. Na primeira execução ele extrai o FFmpeg (verificado
   por hash) para `%LOCALAPPDATA%\TayCam\ffmpeg\` — leva alguns segundos.
3. **SmartScreen/antivírus**: o `.exe` não é assinado digitalmente, então o
   Windows pode mostrar "O Windows protegeu o computador". Confira se o
   arquivo veio do artifact do seu repositório (compare o SHA-256 com o
   `.sha256` usando `Get-FileHash .\TayCam-v0.1.0.exe` no PowerShell) e
   clique em **Mais informações → Executar assim mesmo**. Alguns antivírus
   estranham executável novo que registra câmera virtual; se o seu
   bloquear, restaure o arquivo da quarentena e crie uma exceção para a
   pasta onde o TayCam fica.

Requisitos: Windows 10 22H2 ou Windows 11, 64-bit. Para USB, também o app
**Dispositivos Apple (Apple Devices)** ou o iTunes (instala o serviço
usbmuxd).

## 2. Conectar ao iPhone (Wi-Fi ou USB)

1. Abra o TayCam no iPhone e anote o código de 6 dígitos (ou o QR Code).
2. **Wi-Fi**: no Windows, clique em *Procurar* (descoberta mDNS), ou digite
   o IP do iPhone, ou cole o conteúdo do QR e clique em *Aplicar*. Use
   rede 5 GHz perto do roteador para 4K30 estável.
3. **USB** (recomendado para 4K60): conecte o cabo, desbloqueie o iPhone e
   toque em *Confiar* se aparecer. Se o app disser que o serviço da Apple
   não está ativo, instale/abre o **Dispositivos Apple**, confira se o
   cabo transmite dados (não só carga) e clique em *Verificar novamente*.
4. Digite o código e clique em **Conectar**. O preview aparece e todos os
   controles (lente, resolução/FPS reais, zoom, foco, exposição, balanço
   de branco, estabilização, torch, rotação, espelhamento, microfone)
   sincronizam com o iPhone nos dois sentidos.

## 3. Registrar a câmera virtual "TayCam" (recomendado)

1. No painel **Saída — câmera virtual e zero-admin**, confira o status
   (começa como *Não registrada*).
2. Clique em **Registrar Câmera Virtual** e confirme a janela de
   administrador do Windows (UAC). É uma vez só: a DLL é copiada para
   `%ProgramData%\TayCam\VirtualCamera\` e registrada como dispositivo de
   captura DirectShow. Se você recusar o UAC, nada muda e o app avisa —
   pode clicar de novo quando quiser.
3. Deixe ligado **Publicar vídeo na câmera virtual "TayCam"**.
4. No aplicativo de destino, escolha a câmera **TayCam**:
   - **Discord**: Configurações do usuário → Voz e vídeo → Câmera → TayCam.
   - **Zoom**: Configurações → Vídeo → Câmera → TayCam.
   - **Google Meet** (Chrome/Edge): Configurações → Vídeo → Câmera → TayCam.
   - **Chrome/Edge** em geral: `chrome://settings/content/camera` (ou
     `edge://settings/content/camera`) → TayCam; sites pedem permissão de
     câmera normalmente.
   - **Teams**: Configurações → Dispositivos → Câmera → TayCam.
   - **OBS**: Fontes → + → Dispositivo de captura de vídeo → TayCam
     (resolução/FPS personalizados até 3840×2160 a 60 fps, se o iPhone
     estiver entregando isso).
   Se o aplicativo já estava aberto antes do registro, feche e reabra para
   ele enumerar a câmera nova.
5. Sem iPhone conectado (ou com o TayCam fechado), quem escolher a câmera
   TayCam vê o quadro **"TAYCAM / AGUARDANDO IPHONE"** — é o sinal de que
   o registro está certo e só falta conectar.

Resolução/FPS que cada app recebe são os que ele negociar (até
3840×2160@60); o TayCam escala o frame do iPhone para o formato pedido,
preservando o aspecto. Para a melhor qualidade, deixe o iPhone na
resolução/FPS que você quer entregar (ex.: 4K60 via USB para OBS,
1080p30 via Wi-Fi para chamada).

## 4. Modo Zero-Admin (sem registrar nada)

Não quer/pode registrar a câmera no sistema? Clique em
**Modo Zero-Admin (janela limpa p/ OBS/Discord)**: abre uma janela sem
bordas só com o vídeo.

- **OBS**: Fontes → + → Captura de janela → "TayCam — Captura limpa".
- **Discord/Meet/Teams**: compartilhe essa janela na chamada.
- Arrastar move a janela; duplo clique ou Esc fecha.

Zero-admin não toca o registro do Windows nem pede administrador. A
limitação é ser captura de janela (a janela precisa ficar aberta e não
minimizada), em vez de câmera de verdade.

## 5. Desregistrar e limpar tudo

Clique em **Desregistrar e Limpar Tudo** e confirme o UAC: o registro COM
e o da categoria de captura são removidos e a pasta
`%ProgramData%\TayCam\VirtualCamera\` é apagada. Feche antes os
aplicativos que estejam usando a câmera TayCam (com a DLL em uso, o
Windows não deixa apagar o arquivo e o app avisa o que ficou). Depois
disso, "TayCam" some da lista de câmeras; o Modo Zero-Admin continua
funcionando.

## 6. Problemas comuns

- **A câmera TayCam não aparece no aplicativo**: confirme o status
  *Registrada* no TayCam (botão *Verificar novamente*); feche e reabra o
  aplicativo de destino; confira se ele é 64-bit (a DLL é 64-bit, apps
  32-bit não a enxergam); no Windows, Configurações → Privacidade e
  segurança → Câmera precisa permitir acesso à câmera para aplicativos de
  desktop.
- **Status "Requer reparo"**: o registro existe mas a DLL sumiu ou a
  câmera saiu da categoria de captura (limpeza de registro, antivírus).
  Clique em **Registrar Câmera Virtual** para reparar.
- **Só aparece o quadro de espera**: registro certo, falta vídeo —
  conecte o iPhone no TayCam, confira o toggle *Publicar vídeo na câmera
  virtual* e veja se o preview do TayCam está mostrando imagem. Se o
  preview está preto, o problema é a conexão/decoder, não a câmera
  virtual (a barra de telemetria mostra resolução, FPS e decoder ativo).
- **Imagem travando/quadriculando no Wi-Fi**: congestionamento — aproxime
  do roteador 5 GHz, reduza bitrate/resolução ou use o cabo USB (4K60 é
  recomendado via USB).
- **USB não encontra o iPhone**: serviço da Apple parado ou ausente —
  instale o **Dispositivos Apple** (Microsoft Store) ou o iTunes,
  desbloqueie o iPhone, toque em *Confiar*, troque de cabo/porta e clique
  em *Verificar novamente* no TayCam.
- **Antivírus/SmartScreen bloqueando**: veja o passo 1. O TayCam é local:
  nada sai da sua rede, sem telemetria; o único registro no sistema é o da
  câmera virtual, removível pelo botão de desregistrar.
- **Áudio do microfone do iPhone**: sai pelo alto-falante do PC (volume/
  mudo no painel *Áudio local*); para mandar o áudio para uma chamada,
  use o microfone do PC ou um cabo de áudio virtual — a câmera virtual
  TayCam é só vídeo nesta versão.

## Onde ficam os arquivos

| O quê | Onde |
|---|---|
| FFmpeg extraído (1ª execução) | `%LOCALAPPDATA%\TayCam\ffmpeg\<versão>\` |
| DLL da câmera virtual registrada | `%ProgramData%\TayCam\VirtualCamera\` |
| Perfis, preferências, logs | `%LOCALAPPDATA%\TayCam\` |
