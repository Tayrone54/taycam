# TayCam Protocol v1

Especificação única de descoberta, controle e streaming entre o app iOS
(servidor) e o programa Windows (cliente). Implementada no iOS na Etapa 1;
o Windows (Etapa 3) implementa o mesmo documento sem desvios.

## 1. Transporte

- **Um único stream TCP multiplexado** carrega controle, vídeo e áudio.
- **Wi-Fi**: o Windows conecta direto em `IP-do-iPhone:27016`.
- **USB (Etapa 3)**: o Windows conecta no serviço usbmuxd local
  (`127.0.0.1:27015`, provido pelo Apple Mobile Device Service), envia a
  requisição `Connect` do protocolo usbmuxd pedindo a porta **27016** do
  aparelho e, a partir daí, o stream é byte a byte idêntico ao do Wi-Fi.
  O iPhone não distingue o transporte pelo socket; quem declara o modo é o
  Windows, no campo `transport` do `HELLO_WINDOWS` (`"wifi"` ou `"usb"`).
- **Descoberta (Wi-Fi)**: Bonjour/mDNS, serviço `_taycam._tcp`, porta 27016,
  TXT `version=1` e `device=<nome do aparelho>`. Alternativas: IP manual e
  QR Code com URI `taycam://connect?host=<ip>&port=27016&code=<6 dígitos>`.
- **Um cliente por vez**: uma segunda conexão simultânea é recusada com
  `ERROR` código `busy` e encerrada.
- TCP foi escolhido (em vez de UDP) porque o mesmo stream precisa funcionar
  sobre o túnel usbmuxd, que só redireciona TCP. A latência é controlada por
  `TCP_NODELAY`, fila de envio limitada e descarte de P-frames (seção 7).

## 2. Frame binário (header fixo de 32 bytes, big-endian)

Todo pacote no stream é: header de 32 bytes + `payloadLength` bytes.

| Offset | Tamanho | Tipo | Campo | Valor |
|---:|---:|---|---|---|
| 0 | 4 | bytes | `magic` | ASCII `"TCAM"` (`54 43 41 4D`) |
| 4 | 1 | u8 | `version` | `1` |
| 5 | 1 | u8 | `type` | ver seção 3 |
| 6 | 2 | u16 BE | `flags` | ver seção 4 |
| 8 | 2 | u16 BE | `headerLength` | `32` |
| 10 | 2 | u16 BE | `reserved` | `0` (ignorar ao receber) |
| 12 | 4 | u32 BE | `payloadLength` | bytes após o header |
| 16 | 8 | u64 BE | `sequence` | monotônico por remetente, começa em 0 |
| 24 | 8 | i64 BE | `ptsMicroseconds` | relógio host do iPhone, µs; `0` em controle |

Soma: 4+1+1+2+2+2+4+8+8 = **32 bytes**.

Regras defensivas do receptor:

- `magic` errado ou `version != 1` → encerrar a conexão.
- `headerLength != 32` → encerrar (versões futuras podem estender).
- `payloadLength` máximo: **16 MiB** (16.777.216) para qualquer tipo;
  acima disso, encerrar a conexão sem alocar o buffer.
- Leitura incremental: o receptor acumula bytes até completar header e
  depois payload; nunca assume que um `recv` equivale a um frame.

## 3. Tipos de mensagem (`type`)

| Código | Nome | Direção | Payload |
|---:|---|---|---|
| `0x01` | `HELLO_WINDOWS` | Windows → iPhone | JSON |
| `0x02` | `HELLO_IOS` | iPhone → Windows | JSON |
| `0x03` | `COMMAND` | Windows → iPhone | JSON (patch parcial) |
| `0x04` | `STATE` | iPhone → Windows | JSON (estado completo) |
| `0x05` | `ACK` | iPhone → Windows | JSON |
| `0x06` | `ERROR` | ambos | JSON |
| `0x07` | `VIDEO_CONFIG` | iPhone → Windows | JSON + parameter sets em base64 |
| `0x08` | `VIDEO_FRAME` | iPhone → Windows | Annex B (H.264 ou HEVC) |
| `0x09` | `AUDIO_CONFIG` | iPhone → Windows | JSON |
| `0x0A` | `AUDIO_FRAME` | iPhone → Windows | PCM s16le interleaved |
| `0x0B` | `PING` | ambos | JSON `{"sentAtMicroseconds":…}` |
| `0x0C` | `PONG` | ambos | eco do payload do `PING` |
| `0x0D` | `REQUEST_KEYFRAME` | Windows → iPhone | vazio |
| `0x0E` | `BYE` | ambos | vazio ou JSON `{"reason":"…"}` |

## 4. Flags (`flags`, u16)

| Bit(s) | Significado |
|---|---|
| 0 | Keyframe (IDR) — só `VIDEO_FRAME` |
| 1 | Espelhado (mirrored) no momento da captura |
| 2–3 | Rotação de saída: `0`=0°, `1`=90°, `2`=180°, `3`=270° (horário) |
| 4 | HDR ativo neste frame |
| 5–15 | Reservados, enviar `0` |

Rotação e espelhamento são **metadados**: os pixels saem como capturados e
o Windows aplica rotação/espelhamento na decodificação/saída. Isso evita
recodificar no iPhone só para girar a imagem.

## 5. Payloads JSON (UTF-8)

Chaves em camelCase. Números são JSON numbers; enums são strings minúsculas
conforme os exemplos em `examples/`. Campos desconhecidos devem ser
ignorados pelo receptor (compatibilidade futura).

### 5.1 Handshake

1. Windows conecta e envia `HELLO_WINDOWS` **primeiro**:
   `protocolVersion`, `appVersion`, `transport` (`wifi`|`usb`),
   `pairingCode` (6 dígitos exibidos no iPhone ou lidos do QR).
2. iPhone valida o código. Inválido → `ERROR` `invalid_pairing_code` e
   fecha. Válido → responde `HELLO_IOS` com `protocolVersion`,
   `appVersion`, `device` (`name`, `model`, `systemVersion`),
   `capabilities` completas (seção 6) e `state` atual (seção 5.3).
3. Em seguida o iPhone envia `VIDEO_CONFIG`, `AUDIO_CONFIG` (se o
   microfone estiver ligado) e força um keyframe no próximo `VIDEO_FRAME`.
4. Qualquer mensagem de controle antes do handshake (exceto `BYE`) →
   `ERROR` `handshake_required` e fecha.

### 5.2 `COMMAND` (patch parcial)

```json
{ "commandId": "win-0001", "origin": "windows", "patch": { "zoom": 2.0 } }
```

- `patch` contém somente os campos alterados (mesmos nomes do `STATE`).
- O iPhone **clampa** cada valor ao que o hardware/formato atual suporta,
  aplica, incrementa `revision`, responde `ACK`
  (`commandId`, `revision`, `accepted`) e transmite o `STATE` completo.
- Alterações feitas na tela do iPhone seguem o mesmo caminho de aplicação e
  geram `STATE` com `origin` implícito do aparelho; o Windows apenas reflete
  o `STATE` recebido e **não** devolve `COMMAND` em resposta (sem eco).
- Controles contínuos (zoom, ISO etc.) devem ser limitados a ~10 envios/s
  por lado; o `STATE` final sempre carrega o valor exato aplicado.

### 5.3 `STATE` (completo, fonte da verdade)

Campos: `revision` (u64 monotônico), `streaming`, `lensId`, `formatId`,
`width`, `height`, `fps`, `codec` (`h264`|`hevc`), `bitrateBps`, `zoom`,
`focusMode` (`auto`|`locked`|`manual`), `lensPosition` (0–1),
`exposureMode` (`auto`|`locked`|`custom`), `iso`, `shutterSeconds`,
`whiteBalanceMode` (`auto`|`locked`|`manual`), `whiteBalanceTemperature`
(Kelvin), `whiteBalanceTint`, `stabilization`
(`off`|`standard`|`cinematic`), `torchEnabled`, `torchLevel` (0–1),
`rotationDegrees` (0/90/180/270), `mirrored`, `hdrEnabled`,
`microphoneEnabled`, `droppedFrames` (contador da sessão).

### 5.4 `VIDEO_CONFIG`

Enviado no handshake e sempre que lente/formato/codec/HDR mudarem (antes do
próximo keyframe): `codec`, `width`, `height`, `fps`, `bitrateBps`,
`rotationDegrees`, `mirrored`, `hdrEnabled`, `formatId` e
`parameterSets` (array base64: SPS/PPS no H.264; VPS/SPS/PPS no HEVC, sem
start codes). O receptor deve reinicializar o decoder ao recebê-lo.

### 5.5 `VIDEO_FRAME`

Payload Annex B: NAL units prefixadas por start code `00 00 00 01`.
Conversão AVCC→Annex B é feita no iPhone. Em keyframes, os parameter sets
são repetidos no início do payload (antes do IDR), para o receptor poder
sincronizar mesmo perdendo o `VIDEO_CONFIG`. `ptsMicroseconds` é o PTS de
captura no relógio host. Sem B-frames: ordem de decodificação = ordem de
exibição, PTS estritamente crescente.

### 5.6 Áudio

`AUDIO_CONFIG`: `encoding` = `"pcm_s16le"`, `sampleRate` = 48000,
`channels` (1 ou 2, conforme a entrada do aparelho), `bitsPerSample` = 16.
`AUDIO_FRAME`: amostras interleaved little-endian, `ptsMicroseconds` no
**mesmo relógio host** do vídeo (sincronia A/V por PTS no Windows).
Desligado por padrão; ligar/desligar é o campo `microphoneEnabled` do
`STATE`/`COMMAND`. PCM foi escolhido por latência zero de codec e
simplicidade; a ~1,5 Mbps (48 kHz estéreo) é aceitável em Wi-Fi 5 GHz e
irrelevante no USB.

### 5.7 `PING`/`PONG`, `REQUEST_KEYFRAME`, `ERROR`, `BYE`

- `PING` carrega `sentAtMicroseconds` do relógio de quem envia; o receptor
  responde `PONG` ecoando o payload. RTT = agora − `sentAtMicroseconds`
  (relógios não precisam estar sincronizados). Recomendado a cada 1 s.
- `REQUEST_KEYFRAME`: o próximo frame de vídeo será IDR com parameter sets.
  O Windows pede ao conectar, ao reinicializar o decoder ou ao detectar
  perda de sincronia.
- `ERROR`: `code` (string estável), `message` (humana), `commandId`
  opcional. Códigos v1: `invalid_pairing_code`, `handshake_required`,
  `busy`, `unsupported_value`, `camera_unavailable`, `internal`.
- `BYE`: encerramento limpo; quem recebe fecha o socket.

## 6. Capabilities (dinâmicas, sem lista fixa)

`HELLO_IOS.capabilities.lenses[]` — uma entrada por lente física descoberta
via `AVCaptureDevice.DiscoverySession` (ultra-wide, wide, telephoto,
frontal, true-depth quando existir):

- `id` (uniqueID do aparelho), `name`, `position` (`back`|`front`),
  `kind` (`ultraWide`|`wide`|`telephoto`|`trueDepth`|`wideFront`…),
  `hasTorch`, `minZoom`, `maxZoom`, `minISO`, `maxISO`,
  `minExposureSeconds`, `maxExposureSeconds`, `supportsFocusLock`,
  `supportsManualFocus`, `supportsWhiteBalanceLock`,
  `supportsManualWhiteBalance`, `stabilizationModes[]`.
- `formats[]`: todos os `AVCaptureDevice.Format` reais da lente:
  `id` estável, `width`, `height`, `minFps`, `maxFps`, `hdrSupported`,
  `fieldOfView`, `pixelFormat` (FourCC). Resoluções e FPS da UI derivam
  daqui — 4K60 só aparece se um formato real o anunciar.

## 7. Backpressure e latência

- Fila de envio do iPhone limitada (frames de vídeo pendentes). Se
  congestionar (Wi-Fi ruim), o iPhone **descarta P-frames enfileirados**,
  conta em `droppedFrames` e força IDR assim que a fila drenar — nunca
  acumula segundos de atraso.
- Encoder em modo real-time, sem reordenação de frames (sem B-frames),
  keyframe a cada 2 s e sob demanda.
- O Windows deve manter jitter buffer mínimo (1–2 frames) e descartar para
  o frame mais recente em caso de atraso, pedindo `REQUEST_KEYFRAME` se
  perder um IDR.

## 8. Segurança e privacidade

- Tudo é local: nenhum servidor externo, nenhuma telemetria.
- O código de pareamento protege contra outro aparelho na mesma rede
  conectar sem o usuário ver; ele muda quando o usuário toca em regenerar.
- O tráfego não é criptografado (rede local / cabo). Não exponha a porta
  27016 para a internet.
