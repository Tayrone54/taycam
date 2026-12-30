# Instalar o TayCam no iPhone a partir do Windows (grátis, sem Mac)

Guia objetivo para compilar o `.ipa` no GitHub Actions e instalar no iPhone
com Apple ID gratuito, sem conta paga de desenvolvedor e sem Mac.

O IPA gerado pelo workflow é **unsigned** (sem assinatura). Ele não instala
direto: uma ferramenta de sideload no Windows (Sideloadly, AltStore ou
SideStore) re-assina o app com o seu Apple ID gratuito na hora de instalar.
É assim que o sideload gratuito funciona — e é por isso que a assinatura
expira a cada **7 dias** e precisa ser renovada (veja "Limites da conta
gratuita" abaixo).

> Segurança: seu Apple ID e senha só são digitados nos prompts das
> ferramentas oficiais/da Apple no seu PC ou no iPhone. **Nunca** mande
> Apple ID, senha ou código de verificação por chat para ninguém. Baixe as
> ferramentas somente dos sites oficiais: `sideloadly.io`, `altstore.io` e
> `sidestore.io`. A Apple pode pedir verificação em duas etapas (2FA).

## 1. Publicar o monorepo no GitHub e gerar o IPA

Pré-requisito: conta gratuita no GitHub.

1. Crie um repositório novo e vazio no GitHub (ex.: `taycam`), sem README
   inicial, para não gerar conflito no primeiro push.
2. No Windows, extraia o ZIP do TayCam e entre na pasta `taycam-v0.1.0`.
   **O conteúdo de dentro dessa pasta é a raiz do repositório** — ou seja,
   `.github/`, `ios-app/`, `protocol/`, `docs/` e `README.md` ficam na raiz
   do repo, e não dentro de uma pasta `taycam-v0.1.0/` no GitHub. Se o
   `.github` não ficar na raiz, o Actions não encontra o workflow.
3. Envie os arquivos. O caminho mais confiável no Windows é o GitHub
   Desktop ou o Git no PowerShell, dentro da pasta `taycam-v0.1.0`:

   ```powershell
   git init -b main
   git add .
   git commit -m "TayCam v0.1.0 - etapas 1 e 2"
   git remote add origin https://github.com/<seu-usuario>/taycam.git
   git push -u origin main
   ```

   (Troque `<seu-usuario>` e o nome do repo pelos seus. O upload pelo site
   do GitHub também funciona, mas costuma ignorar pastas ocultas como
   `.github` ao arrastar — por isso Git/GitHub Desktop é o recomendado.)
4. No GitHub, abra a aba **Actions** do repositório. Se aparecer um aviso
   para habilitar workflows, confirme em **I understand my workflows,
   enable them**.
5. O workflow **Build iOS IPA** roda sozinho no push para `main` quando
   algo em `ios-app/` muda. Para rodar na mão: **Actions → Build iOS IPA →
   Run workflow → Run workflow**.
6. Espere o job terminar verde. Abra a execução concluída e baixe o
   artifact **TayCam-ipa-v0.1.0** na seção **Artifacts**, no fim da página.
7. O artifact baixa como um **ZIP**. Extraia: dentro vêm
   `TayCam-v0.1.0-unsigned.ipa` e `TayCam-v0.1.0-unsigned.ipa.sha256`.
8. (Opcional, recomendado) Confira a integridade no PowerShell, na pasta
   extraída, e compare com o conteúdo do arquivo `.sha256`:

   ```powershell
   Get-FileHash .\TayCam-v0.1.0-unsigned.ipa -Algorithm SHA256
   ```

Se o workflow falhar (vermelho), baixe o artifact **xcodebuild-log** da
execução: é o log completo da compilação, necessário para diagnosticar.

## 2. Pré-requisitos no Windows e no iPhone

1. Cabo USB (Lightning ou USB-C, conforme o iPhone) — de preferência o
   original ou um cabo de dados, não só de carga.
2. Drivers/serviço da Apple no Windows: instale o app oficial
   **Dispositivos Apple (Apple Devices)** da Microsoft Store **ou** o
   **iTunes**. É isso que instala o serviço que enxerga o iPhone por USB
   (e que a Etapa 3 vai usar para o modo USB do TayCam). Para o AltStore,
   siga a instrução do site oficial: iTunes e iCloud nas versões de
   desktop da Apple (não as da Microsoft Store).
3. Apple ID gratuito (o seu de sempre serve; não precisa pagar o programa
   de desenvolvedor).
4. Conecte o iPhone por USB, desbloqueie a tela e toque em **Confiar**
   quando o iPhone perguntar se confia neste computador (digite o código
   do iPhone se pedir).

## 3. Ativar o Modo Desenvolvedor (iOS 16+)

Sem isso, app sideload não abre.

1. No iPhone: **Ajustes → Privacidade e Segurança → Modo Desenvolvedor**.
2. Ligue a chave e confirme **Reiniciar**.
3. Depois que o iPhone reiniciar e você desbloquear, confirme **Ativar**
   e digite o código do aparelho.
4. Se a opção **Modo Desenvolvedor** não aparecer, instale o app primeiro
   por um dos caminhos abaixo (ou conecte o iPhone ao PC com o iTunes/
   Apple Devices aberto) e volte a este menu — no iOS 16+ a opção costuma
   só aparecer depois da primeira tentativa de instalar um app de
   desenvolvedor.

## 4. Instalar o IPA (escolha um caminho)

### Caminho A — Sideloadly (mais simples)

1. Baixe e instale o Sideloadly de `sideloadly.io` e abra o programa.
2. Conecte o iPhone por USB e desbloqueie a tela. O aparelho deve
   aparecer no campo de dispositivo do Sideloadly.
3. Arraste `TayCam-v0.1.0-unsigned.ipa` para a janela do Sideloadly (ou
   clique no ícone de IPA e selecione o arquivo).
4. Digite seu Apple ID no campo indicado e clique em **Start**. A senha
   é pedida num prompt do próprio Sideloadly/Apple, e o 2FA pode ser
   solicitado — digite só ali.
5. Aguarde a instalação terminar (o Sideloadly assina e instala; pode
   levar um minuto). O ícone do TayCam aparece na tela de início.
6. Confie no certificado (seção 5) e abra o app.
7. Renovação: repita o processo antes de completar 7 dias. Renovar por
   cima **não apaga os dados** do app.

### Caminho B — AltStore + AltServer (renova por Wi-Fi com o PC ligado)

1. Instale o iTunes e o iCloud de desktop da Apple (instrução oficial do
   AltStore para Windows) e baixe o AltServer de `altstore.io`.
2. Abra o AltServer (ele fica na bandeja do sistema, perto do relógio).
3. Com o iPhone conectado por USB e desbloqueado, clique no ícone do
   AltServer → **Install AltStore** → selecione seu iPhone e entre com o
   Apple ID quando pedido (2FA pode ser solicitado).
4. O AltStore é instalado no iPhone. Confie no certificado (seção 5),
   abra o AltStore e entre com o mesmo Apple ID em **Settings**.
5. Envie o `TayCam-v0.1.0-unsigned.ipa` para o iPhone (AirDrop não existe
   no Windows: use iCloud Drive, e-mail para você mesmo, ou o app
   Arquivos via cabo) e abra o arquivo com o AltStore, ou use o **+** na
   aba **My Apps** do AltStore para selecionar o IPA.
6. Renovação: com o AltServer rodando no Windows e iPhone e PC na mesma
   rede Wi-Fi, o AltStore renova sozinho em segundo plano; também dá para
   tocar em **Refresh** em My Apps. Sem o AltServer acessível, a
   assinatura expira em 7 dias do mesmo jeito.

### Caminho C — SideStore (renova no próprio iPhone, sem PC toda semana)

1. Baixe o instalador do SideStore de `sidestore.io` e siga o assistente
   oficial no Windows, com o iPhone conectado por USB. A instalação
   inicial é a única etapa que precisa do PC: ela instala o SideStore e
   gera o **pairing file** (arquivo de pareamento) que o SideStore usa
   para falar com o próprio iPhone.
2. Confie no certificado (seção 5), abra o SideStore e entre com seu
   Apple ID gratuito.
3. Ative a VPN local do SideStore quando ele pedir (perfil WireGuard
   local, só para o aparelho falar consigo mesmo; não é uma VPN de
   internet e não manda seu tráfego para fora).
4. Instale o TayCam pelo SideStore: aba **My Apps → +**, selecione o
   `TayCam-v0.1.0-unsigned.ipa` (transfira o arquivo para o iPhone como
   no caminho B) e confirme.
5. Renovação: abra o SideStore com a VPN local ativa e toque em
   **Refresh** — sem PC e sem cabo. É a vantagem dele para não depender
   do computador toda semana.
6. Honesto: o pairing file pode precisar ser gerado de novo em situações
   como restauração do iPhone ou algumas atualizações do iOS; nesse caso,
   repita a instalação inicial com o PC uma vez.

## 5. Confiar no certificado do desenvolvedor

Na primeira abertura, o iOS pode dizer que o desenvolvedor não é
confiável. Resolva assim:

1. **Ajustes → Geral → VPN e Gerenciamento de Dispositivo**.
2. Em **App de Desenvolvedor**, toque no seu Apple ID.
3. Toque em **Confiar em "<seu Apple ID>"** e confirme **Confiar**.
4. Abra o TayCam normalmente.

## 6. Limites da conta gratuita (vale para os três caminhos)

- A assinatura expira em **7 dias**. Renove antes de expirar; renovar por
  cima mantém o app e os dados. Se expirar, o app não abre até renovar/
  reinstalar — os dados normalmente continuam lá ao reinstalar por cima.
- Conta gratuita tem limite de apps sideload **ativos ao mesmo tempo**
  (na prática, 3 por aparelho, contando a própria AltStore/SideStore) e
  limite de App IDs criados por semana. Se estourar, desative/remova um
  app sideload que você não usa e tente de novo.
- As ferramentas podem acrescentar um sufixo ao bundle id ao assinar com
  conta gratuita; isso é normal e não muda o funcionamento do TayCam.
- Nada disso exige pagar o Apple Developer Program. Pagar só removeria o
  prazo de 7 dias e os limites — não é necessário para o TayCam.

## 7. Primeiro uso do TayCam

1. Abra o TayCam e conceda as permissões quando pedidas: **Câmera**
   (obrigatória), **Microfone** (só é usado se você ligar o áudio) e
   **Rede Local** (obrigatória para o Windows encontrar o iPhone no
   Wi-Fi). Se negar alguma sem querer: **Ajustes → TayCam** e ligue as
   chaves manualmente.
2. Confira o preview e os controles: lente, resolução e FPS listados são
   os formatos reais do seu iPhone (4K/60 só aparece se o aparelho
   suportar naquela lente).
3. Na tela ficam o **IP local**, o **código de pareamento de 6 dígitos**
   e o **QR Code** — são eles que o programa do Windows (Etapa 3) vai
   usar para conectar. Sem o programa do Windows ainda, esta etapa prova
   instalação, preview e controles locais.

## 8. Problemas comuns

| Problema | O que fazer |
|---|---|
| Workflow falhou no GitHub | Abra a execução em **Actions**, baixe o artifact **xcodebuild-log** e veja o erro no fim do log. Confira também se `.github/workflows/build-ios-ipa.yml` ficou na **raiz** do repo e se o push foi para a branch `main`. |
| Artifact não aparece | Só aparece quando o job termina verde e fica guardado por 14 dias. Rode de novo em **Actions → Build iOS IPA → Run workflow**. |
| Modo Desenvolvedor não aparece | Instale o app uma vez (ou conecte ao PC com Apple Devices/iTunes aberto), reinicie o iPhone e volte em **Ajustes → Privacidade e Segurança**. |
| "Desenvolvedor não confiável" | Faça a seção 5 (confiar no certificado). |
| App parou de abrir depois de ~1 semana | Assinatura gratuita expirou. Renove pelo mesmo caminho usado na instalação; dados são mantidos ao renovar por cima. |
| Limite de apps/App IDs | Remova ou desative outro app sideload e tente de novo; o limite é da conta gratuita, não do TayCam. |
| iPhone não é detectado no Windows | Troque o cabo (precisa ser de dados), desbloqueie o iPhone, toque em **Confiar**, e confirme que o Apple Devices ou o iTunes está instalado e enxerga o aparelho. Tente outra porta USB. |
| Permissão de rede local negada | **Ajustes → TayCam → Rede Local** ligado; se a chave não existir, apague e reinstale o app para o iOS perguntar de novo. |
| Sideloadly/AltStore pede senha de novo ou 2FA | Normal na primeira assinatura e em renovações espaçadas. Digite só no prompt da ferramenta; nunca compartilhe o código. |
