# Sistema de Controle de Acesso Hospitalar — 8190H (A33_Face)

Solução para gerenciar **30 controladores faciais 8190H** conectados por **TCP/IP**,
com cadastro de face por upload, QR Code de acesso para visitantes (com gestão de
leitos/quartos), gestão de portas/permissões, sincronização multi-dispositivo e log
de acessos auditável.
Rodando **on-premise** (.NET 10 + PostgreSQL).

---

## ⚠️ Decisões de protocolo — leia antes de mexer no Gateway

### 1. Assinaturas do SDK — confirmadas via código-fonte + engenharia reversa do IL
Os nomes de classe (`CommandDetailFactory`, `AddPeosonAndImage`, `AddPersonAndImage_Parameter`,
`IdentificationData`, `ConnectorAllocator`, `ReadSN`, `Data.Person`, `OpenDoor`, etc.) foram
extraídos do projeto de exemplo real `DoNetDrive.Protocol.Fingerprint.Test`
(`TestClass.cs`, `frmPerson.cs`, `frmDoor.cs`, `frmRecord.cs`, `ConnectorAllocatorTestClass.cs`)
e, para o ponto mais ambíguo (`ConnectType`), validados também via `monodis` no IL das DLLs
reais. Repare na grafia `AddPeosonAndImage` (sem "r" em "Peoson") — é assim no SDK.

### 2. TCP vs UDP — resolvido
`CommandDetailFactory.ConnectType` tem exatamente 3 membros (confirmado por IL):
`TCPClient = 0`, `TCPServerClient = 1`, `UDPClient = 2`. Como os 30 controladores são
on-premise com IP fixo conhecido (nosso software disca para eles), `ControllerConnectionFactory`
usa **`ConnectType.TCPClient`** — não `TCPServerClient` (esse é para quando o *controlador*
disca para um servidor nosso, modo "phone home", que não é o nosso cenário) nem `UDPClient`
(só demonstrado no exemplo `TestClass.cs`, não usado aqui).

⚠️ **Caveat não testado com hardware real**: o gateway assume que o 8190H empurra os
eventos de acesso em tempo real (`ConnectorAllocator.TransactionMessage`) pela mesma conexão
TCP que nós abrimos como cliente. Isso não foi confirmado contra um dispositivo físico (não
há um 8190H acessível neste ambiente de desenvolvimento). Validar isso é o primeiro passo ao
ligar o primeiro controlador real — se os eventos não chegarem, o fallback é configurar os
controladores em modo "phone home" (`WriteNetworkServerDetail`) para um `TCPServer` nosso, o
que muda apenas o `ConnectType` em `ControllerConnectionFactory`, não o resto do gateway.

### 3. Imagem de face
Convertida para **480×640 px, ≤120 KB (122880 bytes)** antes do upload. O helper do
fabricante (`ImageTool.ConvertImage`) usa `System.Drawing`/GDI+, que é **Windows-only** desde
o .NET 7 — inviável para uma API ASP.NET Core multiplataforma. Reimplementado em
`HospitalAccess.Gateway.Imaging.FaceImageConverter` com **SkiaSharp** (mesma lógica: resize
preservando aspect ratio, canvas branco 480×640, redução iterativa de qualidade JPEG até
caber no limite). Entrada aceita: **JPEG, PNG e WebP** (`ImageDecoding`, porta única de
imagens vindas de fora); o conversor sempre re-encoda para **JPEG**, que é o que o aparelho
exige. Recusados já no upload, com mensagem para a tela: outros formatos (TIFF, BMP, GIF...),
imagem acima de 50 megapixels (conferido no cabeçalho, antes de alocar) e arquivo incompleto
(upload interrompido — o decodificador anterior completava o JPEG e a foto só falhava no
aparelho, como "sem rosto"). PNG transparente é achatado sobre branco.

> Até nov/2026 era **ImageSharp 2.1.13**: cinco alertas de segurança (GHSA-gwg2-r3hj-4w44,
> GHSA-j3p4-wp97-rph4, GHSA-j9gm-c75j-xc9q, GHSA-wmxv-xphr-5c9g, GHSA-jjfr-hcj7-qf5w — quatro
> deles em TIFF) sem correção na linha 2.x; as versões corrigidas (3.2.0/4.1.2) mudam para a
> licença comercial "Six Labors Split License". O SkiaSharp é MIT. A tela de boas-vindas
> reproduz a posição vertical do texto do ImageSharp, então o X/Y já configurado não muda.
Retornos tratados: `2` (feature code não identificável),
`3` (sem rosto), `4` (duplicada), `0`/outros (falha de CRC32), resultado nulo (handle 0 =
usuário inexistente).

**Validação no upload** (`FacePhotoValidator`, chamado por `UsersController`): a foto é conferida
na hora do cadastro, não na sincronização — antes, um arquivo que nem era imagem era gravado no
banco, entrava na fila e só falhava no aparelho minutos depois, com mensagem longe de quem
cadastrou. Não há detecção facial no servidor (isso exigiria um modelo de visão e é o que o
firmware faz): o que se afirma aqui é que o arquivo é mesmo uma imagem, tem pelo menos 120×160 px
e sobrevive à conversão para o formato do aparelho. Foto sem rosto continua sendo recusada pelo
aparelho (código `3`) — e agora **falha de conversão também é permanente** (`FaceUploadCode.InvalidImage`):
antes a exceção do conversor escapava do gateway e era classificada como transitória, então a
mesma foto quebrada era reenviada a cada varredura, para sempre.

### 4. `WaitRepeatMessage`
Configurável por controlador via `Controller.SupportsWaitRepeatMessage` (só firmware ≥ v4.28).

### 5. QR de acesso: **lido do controlador**, não gerado no servidor — resolvido em 2026-07 (validado em hardware real)
A geração do QR no servidor foi **abandonada**. Descobriu-se, com QRs reais enviados pelo
cliente, que o firmware do FC-8190H cunha o próprio QR — **texto simples**
`user_id={UserCode}_time={microssegundos desde a época Unix}` em Base64, ex.:

```
user_id=1_time=1782921297138761
```

— e valida o QR apresentado na câmera **contra esse texto exato que ele mesmo guardou**. O
campo `time` é definido pelo aparelho no instante do cadastro, em microssegundos, e é
**irreproduzível pelo servidor**: qualquer QR que gerássemos (mesmo com o formato certo) caía
como "QR inválido", porque o `time` não batia com o guardado no device.

A solução é **ler o QR real direto do controlador** pela API HTTP do painel web (ver
[Integração HTTP com o painel web](#integração-http-com-o-painel-web-do-controlador-qr-real--provisionamento--eventos)):
`POST /api/People/GetDetail` devolve o campo `QRCode` já cunhado; se a pessoa ainda não existe
no aparelho, o sistema a provisiona via `POST /api/People/New` (o que faz o firmware cunhar o
QR) e relê. Tudo isso fica em `DeviceQrService` (Api), consumido por
`POST /api/visitors/{id}/qrcode`.

✅ **Validado contra hardware real**: com a URL e a senha do painel configuradas no controlador,
o QR baixado abre a porta normalmente (confirmação do cliente).

O download do QR do visitante (`POST /api/visitors/{id}/qrcode`) passa **exclusivamente** pelo
`DeviceQrService` (lê do aparelho) — não usa mais a geração de texto. O código antigo de geração
(`QrAccessTokenService`, `Rc4.cs`, `VisitorCardNumber.cs` em `HospitalAccess.Application/Qr/`)
**continua no repositório** (ainda referenciado/registrado, com seus testes), mas ficou **fora do
caminho de download do QR do visitante**. Há ainda um endpoint de **fallback manual** para colar
um QR já existente do painel e só re-renderizar o PNG (`POST /api/visitors/qrcode/render`).
`Visitor.ValidUntil` continua sendo a validade que o NOSSO sistema controla
(`IVisitorExpirationJob` revoga automaticamente) e é enviada ao aparelho como `ExpirationDate`
(unix seconds, clampada à faixa aceita pelo firmware) no provisionamento.

### 6. Controlador = porta (não existe entidade `Door` separada)
O hardware 8190H tem **um único relé/porta por controlador** — não há como um controlador
comandar mais de uma porta. Por isso não existe uma entidade `Door`: `Controller` já
representa fisicamente a porta (o antigo campo `RelayIndex`, sempre `0` e ignorado pelo
gateway, foi removido). `AccessPermission` liga
`User`→`Controller` diretamente. Os comandos de porta expostos pelo SDK — `OpenDoor`,
`CloseDoor`, `HoldDoor` (manter aberta), `LockDoor` (trancar mesmo para credencial válida)
e `UnlockDoor` (reverter o trancamento) — ficam em `IDeviceGateway` e são expostos por
controlador em `POST /api/controllers/{id}/{open|close|hold-open|lock|unlock}`.

### 7. Sincronização em segundo plano: fila **paralela entre controladores, serial em cada um**
Criar/editar/excluir um usuário grava no banco e **enfileira** a sincronização com os
controladores **sem aguardar o resultado na requisição HTTP** (o comando ao hardware é TCP
com retries e pode levar minutos se um controlador estiver inacessível — travaria a tela se
fosse síncrono). O modelo de concorrência é a parte mais importante a entender antes de mexer
no gateway/sync:

- **Lock por controlador no gateway** (`DoNetDriveGateway.RunAsync`, um `SemaphoreSlim` por
  `Controller.Id`): **nunca dois comandos no MESMO aparelho ao mesmo tempo**. Sem isso, comandos
  concorrentes no mesmo controlador estouravam com `CommandStatus_Timeout` (ex.: um
  `AddPersonAndImage` de face colidindo com o heartbeat do health-check). Aparelhos DIFERENTES
  rodam em paralelo (locks distintos). Isso vale para TODO comando (sync, porta, health, leitura).
- **Fila de sincronização** (`UserSyncQueue` + `UserSyncQueueWorker`, ~8 workers paralelos):
  substituiu o antigo `Task.Run` fire-and-forget, que gerava N `AddPersonAndImage` concorrentes
  num mesmo controlador durante um lote de cadastros. Agora vários usuários sincronizam em
  paralelo **em controladores diferentes**; um controlador lento bloqueia só o próprio worker,
  não os demais. Coordenação por usuário: no máximo 1 processamento por usuário ao mesmo tempo
  (dedup), com flag de **rerun** para não perder uma edição feita durante o processamento nem
  empilhar duplicatas do job de retry.
- **Progresso e retry**: fica em `DeviceSyncStatus` (Pending/Synced/Failed +
  `RetryCount`/`NextRetryAtUtc`). O `SyncRetryBackgroundService` (varredura `Sync:ScanIntervalSeconds`,
  default 2 min) **reenfileira só os elegíveis** (`SyncRetryPolicy`): `Pending` sempre; `Failed`
  quando o **backoff exponencial** venceu (2→4→8→16→32→60 min, teto 1 h — configurável). Falha
  **permanente** (foto sem rosto, feature ilegível, duplicidade) entra em **quarentena**
  (`NextRetryAtUtc = null`): nunca re-tenta sozinha — destrave com `POST /api/users/sync-failed`
  (botão "Sincronizar com erro"), `POST /api/users/{id}/resync`, reativação ou upload de foto
  nova (conflito de duplicidade tem fluxo próprio substituir/manter). Sem isso, todo usuário
  falho re-enviava a face completa (~120 KB) a cada 2 min, para sempre — a principal fonte de
  sobrecarga de rede nos controladores.
- **Revogação ao editar/remover porta**: ao remover uma permissão, o `DeviceSyncStatus` daquela
  porta permanece `Synced` de propósito — assim o `SyncUserAsync` o **revoga** no hardware (a
  revogação só parte de um status `Synced`). Exclusão de usuário: a linha do `User` (e o
  `DeviceSyncStatus` em cascata) é apagada na hora, então o `UserCode` + controladores são
  capturados *antes* do delete e a revogação é **enfileirada** (`EnqueueRevokeDeleted`).
- **Health-check em paralelo** (`DeviceHealthBackgroundService`): a verificação de "online"
  também é paralela entre controladores. Era em série, então um aparelho lento (~30 s de timeout)
  atrasava a checagem dos seguintes e o `LastSeenUtc` deles envelhecia além do limiar de 3 min —
  fazendo controladores **saudáveis aparecerem "offline"** (test-connection passava, mas o painel
  mostrava offline). Ordem da sonda, da mais barata à mais cara: **push recente** (aparelho
  falou conosco → online sem sonda alguma) → ICMP ping → TCP na porta do painel HTTP
  (`ApiBaseUrl`) → TCP na porta do SDK só como último recurso (`HealthCheck:AllowSdkPortFallback`).
  Regra geral: **paralelizar entre controladores, serializar dentro de cada um.**

### 8. Segurança física (fora do software)
A política **fail-safe vs fail-secure** das portas em queda de energia/rede (isto é: se a
fechadura trava ou libera quando falta energia ou a rede cai) é decisão de projeto físico
predial e **deve ser definida com a equipe de segurança/manutenção do hospital**, em
conjunto com o fabricante da fechadura/fecho eletromagnético de cada porta. O software não
controla nem pode controlar esse comportamento — ele só comanda abertura/fechamento em
operação normal. **Documente a decisão tomada para cada porta fisicamente**, fora deste
repositório (ex.: planilha de portas do projeto elétrico/predial).

### 9. Rede/descoberta, relógio, feriados, grade horária, alarmes, ajustes locais, foto de evento, leitura reversa e Mifare
Funções adicionadas depois da auditoria inicial do protocolo (ver seção "Funções do protocolo
não implementadas" mais abaixo — a maioria virou item desta lista):

- **Rede** (`ReadTCPSetting`/`WriteTCPSetting`, namespace `Door.Door8800.SystemParameter.TCPSetting`):
  ver/reconfigurar IP/máscara/gateway/DNS/portas de um controlador já cadastrado, em
  `GET/PUT /api/controllers/{id}/network` (aba "Rede" na tela de detalhes do controlador).
- **Descoberta** (`SearchControltor`, broadcast UDP com SN especial `0000000000000000` e senha
  `FFFFFFFF`): `POST /api/controllers/discover` varre a rede por alguns segundos e coleta as
  respostas via `CommandCompleteEvent`. **Não validado contra hardware real** — é o item de
  maior risco desta leva, já que broadcast UDP multi-resposta é um padrão diferente do
  request/response usual do restante do gateway.
- **Relógio** (`ReadTime`/`WriteTime`, namespace `Door.Door8800.Time`): `WriteTime` sem
  parâmetro grava o horário atual deste servidor no controlador. `GET/POST /api/controllers/{id}/clock[/sync]`,
  aba "Relógio".
- **Feriados** (Classe V, `Door.Door8800.Holiday`) e **grade horária** (Classe VI,
  `Door.Door8800.TimeGroup` + `Door.Door8800.Data.TimeGroup.WeekTimeGroup/DayTimeGroup/TimeSegment`):
  definições globais mantidas no banco (`Holiday`, `TimeGroupSchedule`/`TimeGroupSegment`) e
  empurradas para **todos** os controladores sob demanda (`POST /api/holidays/sync-all`,
  `POST /api/timegroups/sync-all` — em segundo plano, sem bloquear a resposta, como no item 7).
  A tela de grade horária simplifica para uma janela por dia (o dispositivo suporta até 8);
  o domínio (`TimeGroupSegment.SegmentIndex`) já comporta mais, se precisar no futuro.
  Antes disso, o campo `TimeGroup` do usuário era gravado no dispositivo mas **nada definia o
  que ele significava em termos de horário** — essa é a lacuna que este item fecha.
- **Alarmes** (Classe IIII, `Fingerprint.Alarm.*`): configuração liga/desliga por tipo
  (incêndio, lista negra, sabotagem, credencial inválida, coação, timeout de abertura,
  liberação por credencial válida) em `GET/PUT /api/controllers/{id}/alarm-settings`, mais
  `POST /api/controllers/{id}/alarm-clear` para silenciar. O alarme de sensor de porta
  (magnético) não tem tela de configuração (a escrita exige uma grade horária completa no
  protocolo — desproporcional para esta função), mas o **evento** ainda é capturado em
  tempo real. Eventos de alarme chegam pelo mesmo `TransactionMessage` do SDK como **log de
  sistema** (`SystemTransaction`, envelope com `CmdIndex == 3` — protocolo Classe IX §9.4;
  códigos 14–20 disparam e 21–27 limpam), classificados por `TransactionCodeClassifier.TryMapSystemAlarm`
  em `DoNetDriveGateway.OnTransactionMessage`, gravados em `AlarmEvent` (`AlarmEventRecorder`,
  mesmo padrão do `AccessEventRecorder`) e consultáveis em `/api/alarmevents` (com CSV).
- **Ajustes locais do quiosque** (`Fingerprint.SystemParameter.*`: idioma, volume, luz de
  preenchimento, detecção de máscara, temperatura — detecção/alarme/exibição —, distância de
  reconhecimento facial, detecção de vida/liveness): `GET/PUT /api/controllers/{id}/kiosk-settings`,
  aba "Ajustes Locais". "Não perturbe"/clima/indicador de limpeza do protocolo original **não
  têm classe correspondente neste SDK** (provavelmente uma versão de firmware/SDK mais nova) —
  não implementados.
- **Foto do evento** (Classe XI, `ReadTransactionAndImageDatabase`): o SDK grava as fotos em
  disco (pasta temporária por controlador), não em memória — o gateway lê os arquivos depois
  e associa a cada registro **pela ordem cronológica** (o nome de arquivo gerado pelo SDK não
  é documentado no material de referência disponível). `POST /api/controllers/{id}/event-photos/download`
  + `GET .../event-photos` + `GET .../event-photos/{photoId}/image`, persistidas em `EventPhoto`.
- **Leitura reversa / auditoria** (`ReadPersonDataBase`, Classe VII): compara os `UserCode`
  efetivamente cadastrados no controlador com as permissões do banco, sem persistir nada —
  auditoria sob demanda em `GET /api/controllers/{id}/personnel-audit` (faltantes vêm
  enriquecidos com id/nome/código) ou de **todos os controladores de uma vez** em
  `GET /api/controllers/personnel-audit-all` (leituras em paralelo com teto de concorrência;
  falha de um aparelho não derruba os demais). Cada faltante pode ser reenviado
  individualmente por `POST .../personnel-audit/repair/{userId}`.
- **Cartões Mifare**: o SDK **não abstrai a estrutura de setor Mifare** (Apêndices 10-13 do
  protocolo) — só expõe `Person.CardData` (um `uint`). Por isso o suporte aqui se limita a
  associar um número de cartão a um usuário (`User.CardNumber`), enviado ao controlador
  junto com o cadastro de face normal. Programar/formatar o cartão físico (senha dinâmica de
  setor, código de rolagem) exigiria um leitor/gravador de cartão dedicado, fora do alcance
  deste sistema.

⚠️ Estas áreas foram implementadas contra as DLLs reais do SDK (compilação verificada,
nomes de classe/propriedade confirmados via `monodis` quando o código de exemplo não deixava
claro), mas **nenhuma delas foi testada contra um 8190H físico** — mesma limitação já
registrada nas seções 1-2 para o restante do gateway.

---

## Aparelho chama o servidor (phone-home TCP) — para usar DHCP

**Problema:** o MAC dos 8190H é aleatório a cada reinício, então com DHCP o IP muda e o
servidor (que disca para o IP cadastrado) perde o aparelho. A relocalização por broadcast
remenda isso, mas depende de varredura e de estar na mesma L2.

**Solução:** inverter quem disca. No modo cliente "TCP Client" do protocolo (0x01 0x30), o
aparelho abre a conexão com o nosso servidor TCP e manda keep-alive (0x19 0x22) com o
**número de série**. O servidor reconhece o aparelho pelo SN, responde pela mesma conexão e
passa a mandar os comandos por ela (`CommandDetailFactory.ConnectType.TCPServerClient` + a chave
do canal, como o modo "TCP Server" do demo oficial). O IP deixa de importar; o do cadastro
acompanha a conexão (`PhoneHomeBackgroundService`, auditado como `IpPhoneHome a→b`).

**Por porta**, `Controller.ConnectionMode = TcpServerClient`. As demais continuam no modo em
que o servidor disca — os dois modos convivem.

### Configuração do servidor
Seção `PhoneHome` (ver `appsettings.example.json`; em produção, variáveis no `api.env`):
`PhoneHome__Enabled=true`, `PhoneHome__Port` (padrão 8000), `PhoneHome__AdvertisedServerIp`
(IPv4 deste servidor na rede dos aparelhos — é o que fica gravado neles). Libere a porta no
firewall do servidor **para a rede dos aparelhos**. Na subida, o log diz
`Phone-home: servidor TCP escutando em …` (ou o erro, se a porta estiver ocupada).

### Ativar numa porta (piloto)
Roteiro completo do piloto, com portas sugeridas, testes e volta atrás:
[`docs/piloto-phone-home.md`](docs/piloto-phone-home.md).

Tela do controlador → aba **Rede** → "Aparelho chama o servidor" → **Ativar nesta porta**.
Pelo canal que já funciona, o servidor grava no aparelho o keep-alive, o modo cliente TCP e o
IP/porta do servidor (sem mexer no IP/DHCP do próprio aparelho) e pede a conexão. **Só depois
que a conexão chega** (até 30 s) a porta troca de modo no cadastro; se não chegar, nada muda e
a tela mostra o motivo que o aparelho reportou. "Verificar no aparelho" lê o estado do modo
cliente direto do aparelho (modo, servidor, conectado, último keep-alive).

Com a porta ativa e conectada, **aí sim** ligue o DHCP na mesma aba e salve. Desativar volta a
porta ao modo em que o servidor disca (desliga o modo cliente no aparelho; "trocar só o
cadastro" se ele não responder).

### Comportamento
- Presença (health-check): porta phone-home está online se a conexão dela está aberta. O IP
  cadastrado não é pingado — com DHCP ele pode já ser de outro aparelho. Ela também fica fora da
  relocalização por broadcast.
- Conexão sem nenhum pacote por mais de `IdleTimeoutSeconds` (padrão 3× o keep-alive, mínimo
  90 s) é derrubada para o aparelho reconectar; reconexão substitui e fecha a conexão antiga.
- Comando para porta phone-home sem conexão aberta falha na hora com mensagem clara, sem
  esperar timeout de rede.
- Aparelho que disca mas não está cadastrado gera aviso no log (1×/hora por SN). Aparelho
  cadastrado no modo antigo que disca não tem o IP alterado — o IP cadastrado é quem manda ali.
- Se o IP novo de um aparelho phone-home ainda estiver no cadastro de outro controlador, o log
  avisa (com DHCP, o servidor discaria para o aparelho errado naquela outra porta).
- **Segurança.** O aparelho se identifica só pelo SN (está na etiqueta), e a senha de
  comunicação não autentica ninguém: ela vai em claro dentro de cada comando. Ou seja, qualquer
  máquina que alcance a porta do servidor pode se dizer uma porta e passaria a receber os
  comandos dela, inclusive as fotos de face dos cadastros. Por isso:
  1. **A porta do servidor só pode ser alcançável a partir da rede exclusiva dos aparelhos**
     (firewall). É a fronteira de confiança real.
  2. Um SN ativo numa conexão não pode ser tomado por outro IP: a conexão nova é recusada (log
     `RECUSADA`) até a original ficar em silêncio por até 60 s. O aparelho que reiniciou e pegou
     IP novo do DHCP entra assim que a conexão antiga silenciar; reconexão do mesmo IP entra na hora.
  3. Evento de acesso/alarme que chega por phone-home de uma porta que **não** está nesse modo
     é descartado (não vai para o log de auditoria); a coleta offline recupera os legítimos.
  4. Toda troca de IP fica na auditoria do controlador (`IpPhoneHome a→b`). Uma troca que ninguém
     esperava é o sinal de alguém se passando por um aparelho que estava fora do ar.

### O que foi verificado
Contra as **DLLs reais do SDK** (Core 2.9.0), com um aparelho **simulado** que fala o formato
de pacote do documento de protocolo (0x7E, SN em ASCII, soma de verificação): o servidor abre a
porta; o keep-alive identifica o SN e recebe resposta (0x19 0xA0 0xA0) pela mesma conexão; um
`ReadSN` real sai pela conexão do aparelho e a resposta volta; desconexão, reconexão (a antiga é
fechada) e conexão muda (derrubada pela varredura) funcionam. Dois comportamentos do SDK
descobertos nesse teste e já tratados: o evento `ClientOnline` **não dispara** nesta versão (a
conexão aceita chega por `ConnectorConnectedEvent`), e `CloseConnector` com um detalhe recriado
pela chave **não fecha** o canal (é preciso `GetConnector(chave).CloseAsync()`). **Não testado
com um 8190H físico** — o piloto em 1-2 portas é essa validação.

---

## Integração HTTP com o painel web do controlador (QR real + provisionamento + eventos)

Além do protocolo binário DoNetDrive por TCP (o Gateway/SDK, seções 1-9), o sistema fala com o
controlador por um **segundo canal: a API REST HTTP do painel web** do próprio FC-8190H. Esse
canal foi introduzido para resolver o QR (seção 5) e reaproveitado para provisionar visitantes
e receber eventos. Todo esse código vive em **`HospitalAccess.Infrastructure/Devices/`**
(`DeviceHttpClient`, `DeviceHttpClientFactory`, `DeviceHttpOptions`, `DeviceErrorCodes`,
`DeviceHttpException`) e é consumido pela camada Api (`DeviceQrService`).

- **Login** — `POST /api/User/Login` com corpo `{"password": MD5(Hash+senha+Hash) em maiúsculas,
  "rememberMe":"true", "Hash": <GUID gerado pelo cliente>}` (não há campo de usuário). O painel
  responde **HTTP 200 mesmo em erro** — o sucesso é lido pelo envelope `{result, content, errCode,
  error}` (`result:false` = falha); o token vem em `content.token`. O token é cacheado em
  `Controller.ApiToken` e revalidado (`CheckToken`); em 401 o cliente refaz o login
  automaticamente.
- **Ler / provisionar pessoa** — `POST /api/People/GetDetail` (lê `QRCode`, `ExpirationDate` etc.),
  `POST /api/People/New` (cadastro/edição — multipart) e `POST /api/People/Delete`. O multipart é
  **byte-exato**: a parte `PeopleJson` vai **sem `Content-Type`** (o firmware derruba a conexão se
  tiver), a foto vai como `image/jpg` (não `image/jpeg`), boundary com prefixo `----facial`.
- **Senha do painel** — global por padrão (`Device:DefaultApiPassword`), com **override por
  controlador** (`Controller.ApiPassword`). A senha do controlador é **criptografada em repouso**
  (mesma `ValueConverter` de DataProtection usada em `CommunicationPassword`), nunca é devolvida
  pelo GET (a API expõe só `HasApiPassword`) e nunca é versionada. `Controller.ApiBaseUrl` vazio =
  controlador só-SDK (sem QR HTTP).
- **TLS** — o painel usa HTTPS com certificado autoassinado. O `DeviceHttpClientFactory` usa um
  `SocketsHttpHandler` compartilhado com bypass de validação de certificado **restrito a esse
  cliente** (o bypass **não** é global — ver a política de segurança do resto do sistema).
- **Eventos (phone-home)** — endpoint `POST /note/insertNoteFace` (`DeviceCallbackController`,
  `[AllowAnonymous]`): o controlador, quando configurado em modo "phone home", empurra os
  reconhecimentos como multipart com `recordJson` **comprimido em gzip** (detectado pelo magic
  `1F 8B`). O endpoint descomprime, faz o parse tolerando **aliases de campo** (`deviceKey`/
  `deviceId`, `employeeId`/`employeeNoString`, etc.), casa o controlador por `SerialNumber` e grava
  um `AccessLog`. É um **canal alternativo** ao `TransactionMessage` do SDK (seção 2) — útil se o
  push por TCP não funcionar no hardware real. Responde `{"success":0,"msg":"OK"}` (0 = OK).
  Como o firmware não envia cabeçalho de autenticação, a rota é anônima e depende de isolamento
  de rede (VLAN/firewall) — garantia EXTERNA ao software. Por isso quatro defesas ficam no código:
  **teto por IP de origem** (`Device:CallbackRateLimitPerMinute`, padrão 120/min — com IP fixo
  por controlador a partição é por aparelho), **teto de corpo de 4 MB** (o corpo é lido inteiro
  para memória), **conferência do IP de origem** contra o `IpAddress` cadastrado do controlador
  que o evento alega ser (casado por SN) e **conferência do canal esperado** (`Controller.EventChannel`,
  ver abaixo). Qualquer divergência sempre vira Warning no log; com `Device:RestrictCallbackToKnownIps=true`
  (IP) ou `Device:RestrictCallbackToPilotControllers=true` (canal) o evento é recusado com 403. O
  padrão é só avisar, para não derrubar instalação com NAT/DHCP no meio ou piloto em configuração —
  ligue depois de confirmar que o aviso não aparece em operação normal.
- **Canal de eventos por controlador (piloto, 2026-11)** — `Controller.EventChannel` (`Sdk` padrão
  ou `HttpPhoneHome`) decide só de onde vêm os registros de acesso de UM controlador específico;
  comando (abrir porta, cadastro de usuário) continua sempre pelo SDK/TCP nos dois casos. Editável
  na tela de Controladores (bloco avançado). Cada `AccessLog` grava `Source` (`Sdk`/`HttpPhoneHome`),
  filtrável/exportável na tela de Log de Acessos — é o jeito de comparar perda de evento numa porta
  que cai muito, com e sem o canal HTTP. **Importante:** trocar o valor aqui NÃO reconfigura o
  aparelho — ele precisa estar configurado FISICAMENTE/localmente para discar phone-home HTTP
  para a URL desta API; não há comando no SDK para fazer isso remotamente (`WriteThirdpartyAPI`
  configura só 3 integrações chinesas fixas, não um endpoint arbitrário — ver
  [`docs/comparativo-zkbio-melhorias.md` §7.4](docs/comparativo-zkbio-melhorias.md)).
- **Mapa de erros** — `DeviceErrorCodes` traduz os `errCode` do painel (ex.: `11` =
  `ExpirationDate` fora da faixa) para mensagens legíveis; as falhas viram `DeviceHttpException`
  e o endpoint devolve 502/422 com a causa.

## Modo de desenvolvimento (tela "Logs (Dev)", só Admin)

Ferramenta de diagnóstico em produção sem acesso ao servidor: com o **modo de desenvolvimento**
ativo (toggle persistido em `SystemSettings`, sobrevive a restart), os logs importantes do
processo — Information+ das categorias `HospitalAccess.*` (sincronização, monitoramento,
health-check, comandos aos controladores) e Warning+ do framework — são espelhados num **ring
buffer em memória** (últimas 2000 linhas, `DevLogBuffer`) e exibidos na tela **Logs (Dev)** com
filtro por nível/texto, botão de ativar/desativar e botão de limpar. API: `GET /api/devlogs`
(busca incremental por id), `POST /api/devlogs/mode`, `DELETE /api/devlogs`. Desligado o custo é
zero; nada vai para disco (o log completo do serviço continua no journal/console) e o conteúdo se
perde no restart — é diagnóstico, não auditoria.

## Configurações pela tela e usuários do sistema

A tela **Configurações** (Admin) administra, sem linha de comando: retenção de dados (LGPD),
a **senha padrão dos aparelhos** (uma só, usada como senha de comunicação E do painel web de
todos os controladores — criptografada em repouso; aparelho com senha própria no cadastro é
exceção), a **integração Home Assistant** (ligar/desligar, URL, token, serviços, com botão
"Testar conexão") e a **tela de boas-vindas** dos leitos (imagem base, URL pública, posição/
fonte/cor). O que for salvo na tela (banco) tem **precedência** sobre o `appsettings`; campo
vazio herda o arquivo — e as mudanças valem imediatamente, sem reiniciar o serviço
(`RuntimeSettingsProvider`). A tela **Usuários do Sistema** (Admin) gerencia os logins da
aplicação e os cargos (Admin/Operador/Recepção), com guardas: o último Admin ativo não pode
ser rebaixado/desativado e ninguém se tranca para fora sozinho.

## Tela "Sincronizações" (`/sync`)

Visão global de TODAS as pendências de sincronização usuário×porta (`GET /api/sync/pending`,
leitura para Admin/Operator/Reception): situação real de cada linha — Pendente, Elegível agora,
Aguardando backoff (com o horário), Quarentena (erro permanente, só ação manual) ou Conflito de
face duplicada — mais a ação pendente (enviar cadastro vs remover da porta), o último erro e o
estado da porta (offline/disjuntor). A tela também responde **"o sistema está de fato
tentando?"**: mostra o que está **na fila** e **sincronizando agora** (estado vivo da
`UserSyncQueue`) e o **heartbeat da varredura automática** (`SyncScanHeartbeat` — última
varredura, quantos reenfileirou, próxima). Botões (Admin/Operator): **Forçar agora** por usuário
(reusa `POST /api/users/{id}/resync` — zera backoff/quarentena e enfileira na hora; funciona
também para visitantes) e **Forçar todas agora** (`POST /api/users/sync-failed`); conflitos
oferecem Substituir/Manter (fluxo próprio). O banner de atenção linka direto para a tela.

## Visitantes temporários (1 visitante = 1 quarto)

O visitante temporário representa um **acompanhante/paciente hospedado num quarto**. Como o QR é
cunhado **por aparelho** (seção 5), a regra de negócio é: **cada visitante fica em exatamente uma
porta/quarto**.

- **Cadastro** (`POST /api/visitors`) exige **exatamente 1 controlador** (o quarto). A tela
  (`VisitorsPage.tsx`) troca a lista de checkboxes por um único `<select>` de quarto.
- **Trocar de quarto** (`PUT /api/visitors/{id}/room`): substitui a permissão pelo novo quarto,
  **remove o cadastro do controlador antigo via HTTP `People/Delete`** (o que **invalida o QR
  antigo**) e dispara a sincronização para o novo — o próximo download de QR já vem cunhado pelo
  novo aparelho. Roda em segundo plano, sem bloquear a resposta (como no item 7).
- **Revogar vs. excluir** — `DELETE /api/visitors/{id}` revoga (mantém histórico);
  `DELETE /api/visitors/{id}/permanent` apaga de vez. A expiração automática
  (`IVisitorExpirationJob`) continua revogando ao passar de `ValidUntil`.

> Um comparativo detalhado com um produto comercial de mercado (ZKTeco ZKBio CVAccess 4.0) e o
> backlog de melhorias priorizado estão em
> [`docs/comparativo-zkbio-melhorias.md`](docs/comparativo-zkbio-melhorias.md).

## Gestão de Leitos + Home Assistant

Módulo de internações na tela **Gestão de Leitos** (`/beds`, perfis Admin/Operator/Reception).
O modelo é **1 leito = 1 controlador/porta**, mas nem toda porta é um leito: só os
controladores marcados com **"É quarto/leito"** no cadastro (campo `IsRoom`) aparecem na
gestão — vestiários, farmácia etc. ficam de fora. A entidade `BedStay` registra cada
internação (índice único filtrado garante no máximo **uma internação ativa por leito**); as
internações encerradas formam o **histórico de mudanças de leito**.

Fluxos (`BedsController`, rota `api/beds`):

- **Internar** (`POST /api/beds/{controllerId}/admit`, `{patientName, validUntil?}`): cria
  automaticamente um **usuário visitante** com o nome do paciente (validade padrão =
  `BedManagement:DefaultStayDurationHours`) com permissão só naquele leito e o envia à fila de
  sincronização — QR de acesso, expiração e revogação reusam todo o fluxo de visitantes já
  validado em hardware. O QR é obtido pelo botão "Ver QR" (endpoint existente
  `POST /api/visitors/{id}/qrcode`). O nome do paciente é digitado manualmente por enquanto
  (integração com o sistema hospitalar fica para o futuro).
- **Transferir** (`POST .../transfer`, `{toControllerId}`): encerra a internação de origem
  (motivo Transfer), abre a nova e move o acesso com a mesma mecânica da troca de quarto de
  visitante (remove do aparelho antigo via HTTP + sincroniza o novo; o QR seguinte já vem
  cunhado pelo novo aparelho).
- **Alta** (`POST .../discharge`): encerra a internação (motivo Discharge) e revoga o acesso.
- **Reexibir boas-vindas** (`POST .../replay-welcome`): regenera o JPG e re-chama o HA (para a
  TV que perdeu o evento).
- **Ação extra do quarto** (`POST .../extra-action`): dispara um serviço do HA **à escolha do
  hospital** (ex.: `script.abrir_frigobar`) com `{room}`. Configurado em **Configurações → Home
  Assistant** (serviço + rótulo do botão); com o serviço vazio, o botão simplesmente não existe.
  O botão aparece em cada leito **com "Quarto no Home Assistant" preenchido**, ocupado ou não —
  é uma ação do quarto, não da internação. Diferente das boas-vindas, aqui a falha **não** é
  silenciosa: sem serviço, sem quarto do HA ou com o HA recusando, o operador recebe a mensagem
  do motivo (o botão é um comando, e comando sem retorno é pior que botão nenhum).

**Tela de boas-vindas (JPG)**: o `WelcomeImageService` parte da **imagem base** do hospital
(`BedManagement:WelcomeBaseImagePath`), desenha o nome do paciente na posição configurada
(centralizado na horizontal por padrão) e salva `leito-<id>.jpg` em
`BedManagement:WelcomeOutputDirectory` — servido publicamente em **`/welcome/*`** (fora do
`wwwroot`, que o build do front pode limpar). A URL enviada ao HA é
`{PublicBaseUrl}/welcome/leito-<id>.jpg?v=<ticks>` (cache-bust). A arte final (e a prévia) é
reduzida para caber em **1280×720** quando a base é maior: é o limite documentado do Google
Cast para imagens — acima disso a TV baixa o arquivo e falha EM SILÊNCIO na exibição, ficando
no splash do HA (visto em produção com base 1920×1080). ⚠️ **Privacidade**: a imagem
pública contém o nome do paciente — mantenha o servidor restrito à rede interna.

**Home Assistant** (`HomeAssistantClient`, seção `HomeAssistant` do `appsettings` — desabilitada
por padrão): REST API do HA na mesma rede com long-lived access token (env
`HomeAssistant__Token`). Na internação/transferência chama `WelcomeService` (ex.:
`script.boas_vindas_leito`) com `{room, patient_name, welcome_image_url}`; na alta/transferência
chama `ClearService` (opcional) com `{room}`; o botão da **ação extra** chama
`ExtraActionService` com `{room}`. O `room` vem do campo **"Quarto no Home Assistant"** do
cadastro do controlador.

**Um script por quarto**: escrever `{quarto}` no nome do serviço faz o sistema trocar o
marcador pelo valor desse campo — com `script.BV_{quarto}` e o quarto `14`, a chamada vai para
`script.BV_14`, e o payload continua o mesmo (`room`, `patient_name`, `welcome_image_url`).
Serve para os três serviços (boas-vindas, limpar TV, ação extra). **Sem** `{quarto}`, vale o
comportamento original: um único script para todos os quartos, que recebe o quarto no payload —
quem já estava configurado assim não precisa mexer em nada.

A **caixa é preservada letra por letra** (`script.BV_14`, não `script.bv_14`): o `entity_id` do
HA costuma ser minúsculo, mas quem configura é quem sabe como os scripts da casa foram criados,
e normalizar aqui trocaria um "serviço não encontrado" claro por um mistério. Com `{quarto}`, o
valor do campo precisa caber num `entity_id` — só letras, dígitos, `_` e `-`; "Quarto 101"
produziria `script.BV_Quarto 101`, que o HA recusa, então o sistema **não chama** e loga o
motivo em vez de falhar em silêncio. O botão **"Reexibir boas-vindas"** devolve o serviço que
foi chamado (`script.BV_14`), o que o torna, na prática, o teste da automação do quarto. Toda chamada é **best-effort**:
falha loga Warning (visível em Logs (Dev)) e nunca bloqueia o fluxo de internação. Exemplo de
script no HA e instruções do token estão comentados no `appsettings.example.json`.

---

## Arquitetura

```
┌──────────────────────────────────────┐
│  HospitalAccess.Api                    │  ← serve também o front-end React
│  (+ Application/Domain/Infra)          │     (SPA em wwwroot/, mesmo processo/porta)
└───┬───────────────────────────────┬──┘
    │ IUserSyncService/IDeviceGateway│ DeviceHttpClient (Infrastructure/Devices)
    │                                │
┌───▼────────────────────┐   binário │ REST HTTP (painel web): QR, cadastro,
│ HospitalAccess.Gateway  │ ◀────────┼────────────────────────▶  30x 8190H
│ (SDK DoNetDrive, TCP/IP)│  DoNetDrive│  + phone-home /note/insertNoteFace ▲
└────────────────────────┘   eventos  └──────────────────────────────────┘
```

Dois canais falam com o mesmo aparelho: o **Gateway/SDK** (protocolo binário DoNetDrive por
TCP, seções 1-9) e o **cliente HTTP** do painel web (`Infrastructure/Devices/`, seção
"Integração HTTP") usado para o QR real, provisionamento de visitante e o callback phone-home.

- **HospitalAccess.Domain** — entidades e enums, sem dependência de framework
  (`Controller` = porta física, com os campos da API HTTP `ApiBaseUrl`/`ApiPassword`/`ApiToken`;
  `UserGroup` para organização de usuários).
- **HospitalAccess.Application** — QR (protocolo puro), contratos de sincronização.
- **HospitalAccess.Infrastructure** — EF Core/PostgreSQL, encoder de QR (QRCoder),
  **cliente HTTP do painel web** (`Devices/`: `DeviceHttpClient` etc.) e criptografia de
  segredos em repouso (DataProtection: `CommunicationPassword`, `ApiPassword`).
- **HospitalAccess.Gateway** — único componente que fala o **protocolo binário** do hardware
  (SDK `DoNetDrive.*`).
- **HospitalAccess.Api** — API REST + JWT + hosted services (sync/expiração de usuários,
  monitoramento em tempo real, coleta offline, health-check, retenção de dados), o
  `DeviceQrService` (QR via HTTP) e o `DeviceCallbackController` (phone-home). Serve
  também o SPA React em `wwwroot/`.
- **HospitalAccess.Web.React** — front-end React (Vite/TS), único front-end. O build gera
  os estáticos em `HospitalAccess.Api/wwwroot/`. O sistema visual inteiro sai das variáveis no
  topo do `index.css` — nenhuma regra adiante traz um literal de cor. **Celular**: a partir de
  900px a navegação vira uma **gaveta** (botão de menu na topbar, véu, fecha ao navegar/Esc);
  abaixo de 600px formulários passam a um campo por linha e os diálogos ocupam a largura; abaixo
  de 420px a topbar fica em ícones. A regra que amarra tudo é que **nada pode rolar a página na
  horizontal**: tabela larga rola dentro do seu `.table-wrap`, nunca arrastando a tela. Layout
  verificado de 320px (piso) a 1440px.
- **HospitalAccess.Tests** — testes unitários (QR, classificador de eventos, conversor de imagem).

## Diagnóstico de desempenho dos aparelhos

Uma linha por comando enviado a um controlador, para responder "por que está lento?" com número
em vez de palpite. **Desligado por padrão**; liga-se em *Diagnóstico* (`/devlogs`), deixa-se
coletar alguns dias, exporta-se o CSV e desliga-se.

O que cada linha separa, e por que isso é o ponto todo:

| Coluna | O que responde |
|---|---|
| `espera_fila_ms` | Quanto tempo o comando esperou a VEZ naquele controlador (os comandos são serializados por aparelho) |
| `duracao_ms` | Quanto tempo o comando levou já com a vez garantida — o aparelho e a rede |
| `fila_profundidade` | Quantos comandos estavam na frente quando este chegou |
| `origem` | Quem pediu: fila de sincronização, comando manual da tela, gestão de leitos, health-check, monitoramento, coleta offline, expiração de visitantes |
| `desfecho` | `Success`, `Failed`, `Timeout`, `GateBusy` (a vez não chegou a tempo), `CircuitOpen`, `Canceled` |
| `payload_bytes` | Bytes enviados — a face pesa ~120 KB, os demais comandos dezenas |
| `timeout_ms` / `tentativas` | O timeout por etapa e as tentativas EFETIVOS do comando (o upload de face sobe para 15 s × 1), não os do cadastro do aparelho |

Espera alta com duração baixa = a fila é nossa (concorrência do sistema). Espera zero com
duração alta = o aparelho ou a rede. Sem essa separação, as duas causas parecem a mesma coisa.

**Achados da primeira coleta (43 h, 24 portas, 15 mil comandos)**: quatro leitoras consumiram
89% de todo o tempo de comunicação, e uma delas (morta, zero sucessos em 1.281 tentativas) levou
55% sozinha. Numa porta saudável a mediana é de **148 ms**. Duas correções vieram daí: o teto de
comando passou a ser **derivado** do que cada comando pede (`CommandHardCap`) em vez de um valor
fixo de 3 min — 290 comandos no teto somavam 14,5 h de espera pura — e a sincronização passou a
**respeitar o disjuntor da porta**, para N usuários não redescobrirem o mesmo aparelho morto N
vezes.

**Achados da coleta de uma semana (nov/2026, 172 h, 67 mil comandos)** — duas delas regressões da
correção anterior:

- **Rebanho na reabertura.** A sincronização marcava todos os usuários de uma porta com o
  disjuntor aberto para o MESMO instante ("reabertura + 1 min"), e o disjuntor era consultado
  antes da fila — então, ao reabrir, até sete uploads de face entravam juntos numa porta que
  continuava morta (142 rajadas, 17,2 h na semana, bloqueando o monitoramento). Correções: o
  comando reconfere o disjuntor DEPOIS de conseguir a vez (os da fila caem na hora quando a
  porta acabou de falhar); o adiamento é sorteado numa janela de 5 min; e porta sem **prova de
  vida** (falhou e não respondeu desde então) recebe primeiro uma sonda barata (`ReadWatchState`,
  ~150 ms, `SondaProvaDeVida` no CSV) — o upload de 100 KB só sai se ela responder. Visitante
  (sem face) segue direto.
- **Teto curto para upload.** O timeout do SDK vale por etapa, e o upload de face vai em várias;
  o teto derivado (15 s × 1 × 1,5 = 22,5 s) abandonou 687 uploads para portas VIVAS com o SDK
  ainda transferindo. O teto agora considera a carga (`CommandHardCap`, vazão mínima de 2 KB/s:
  ~104 KB → ~52 s).

**Achados da coleta de 18 a 24/11/2026** (depois das correções acima): o tempo de aparelho caiu
para a metade (0,183 h por hora), as rajadas sumiram e os 60 cadastros com face do período
terminaram sincronizados, 45 na primeira tentativa. Três ajustes saíram dela:

- **Sonda única por porta.** Cada worker fazia a sua sonda na mesma porta morta, e até 6 dos 8
  ficaram parados esperando a vez (2,2 h). Agora quem chega enquanto uma sonda está em andamento
  recebe o resultado dela.
- **Timeout do rastro lido antes de executar.** O SDK altera o timeout durante a execução, e todo
  upload bem-sucedido aparecia com 6000 ms.
- **Modo manutenção** para porta fora do ar por dias (ver Troubleshooting, item 5).

**Custos e limites**: desligado, nem o registro é montado no caminho do comando. Ligado, a
gravação é assíncrona (fila em memória + INSERT em lote) — o instrumento não pode virar parte do
que está medindo. A fila é limitada e DESCARTA quando cheia; o total descartado aparece no
resumo, porque um CSV com lacuna que se ignora é pior que CSV nenhum. O expurgo automático tem
piso de 1 dia e nunca "reter indefinidamente": é um registro por comando, e esquecido ligado
encheria o disco.

**Privacidade**: nunca guarda nome de pessoa — só o código numérico do usuário.

**Ponto cego conhecido**: um comando que falha ANTES de chegar ao ponto medido (senha de
comunicação indecifrável, SN fora do formato) não gera linha. São erros de cadastro, não de
desempenho, e aparecem como 502 imediato na tela — mas vale lembrar ao ler um CSV com menos
comandos do que o esperado.

## Cópia de segurança (backup)

Rotina automática (`BackupBackgroundService`, ligada por padrão) mais geração sob demanda pela
tela de **Configurações** → *Cópias de segurança* (Admin): **listar, gerar agora, baixar e
remover** (`/api/backups`).

Cada cópia é um **zip único** com três partes:

| Item | Para quê |
|---|---|
| `database.dump` | Banco completo (`pg_dump --format=custom`). |
| `dpkeys/` | **Chaveiro da DataProtection.** |
| `LEIA-ME.txt` | Passo a passo da restauração, gerado junto. |

**Por que o chaveiro vai junto**: as senhas dos controladores (`CommunicationPassword`,
`ApiPassword`) e o token do Home Assistant são cifrados em repouso com esse chaveiro. Restaurar
**só o banco** devolve senhas indecifráveis e **nenhum aparelho volta a funcionar** — é o erro
clássico deste desenho, então as chaves entram no mesmo arquivo em vez de depender de alguém
lembrar. Verificado em teste: restaurando com o chaveiro da cópia a senha volta em claro;
com um chaveiro diferente, `CryptographicException`.

**Pré-requisito**: `pg_dump` no servidor (pacote `postgresql-client`). Sem ele a rotina falha com
mensagem explícita, e a tela mostra o erro em vez de um 500 opaco.

**Onde guardar**: `Backup:Directory` deve apontar para **disco ou volume separado do banco** —
cópia no mesmo disco não protege contra a falha mais comum. A gravabilidade é sondada na subida:
diretório sem permissão vira erro destacado no log e um aviso na tela de Configurações, em vez de
falhar silenciosamente de madrugada.

> ⚠️ **O arquivo contém dados pessoais** (nomes, documentos e **fotos de rosto**) **e as chaves de
> criptografia**. Baixar uma cópia é levar o sistema inteiro para fora do servidor: o endpoint é
> restrito a Admin, todo download é registrado em log com usuário e IP, e o destino do arquivo
> deve ser tão controlado quanto o próprio servidor.

**Teste a restauração periodicamente.** Cópia que nunca foi restaurada é uma esperança, não um
backup — o `LEIA-ME.txt` traz o procedimento completo, incluindo a conferência final (abrir um
controlador e usar "Testar conexão": se a senha for aceita, o chaveiro voltou certo).

## Setup on-premise

> Para um passo a passo completo de instalação em servidor Linux de produção
> (systemd, Nginx com WebSocket, usuário dedicado, backups), veja
> [`docs/instalacao-servidor-linux.md`](docs/instalacao-servidor-linux.md).
>
> Para **acesso remoto** (fora da rede do hospital) via Cloudflare Tunnel, com os bloqueios de
> caminho que impedem a publicação do `/welcome/*` (nome de paciente) e do phone-home anônimo,
> veja [`docs/acesso-remoto-cloudflare.md`](docs/acesso-remoto-cloudflare.md).
>
> Para o **painel de TV dos leitos** (ver e operar a TV do quarto por ADB, sem entrar nele —
> usado para relogar os serviços de streaming), veja
> [`docs/painel-tv-leitos.md`](docs/painel-tv-leitos.md). Exige `android-tools-adb` no servidor
> e **VLAN separada para os quartos**.
>
> As migrations NÃO são aplicadas automaticamente no boot (§13 do guia). Se o binário subir na
> frente do banco, o startup loga "BANCO DESATUALIZADO" com o nome das migrations pendentes e o
> painel mostra uma faixa vermelha com a instrução — aplique o script idempotente e reinicie.
> A seção abaixo é o setup rápido para desenvolvimento local.

### Pré-requisitos
- .NET 10 SDK
- PostgreSQL (12+)
- As DLLs do SDK **DoNetDrive.\*** obtidas do fabricante (não há feed NuGet público):
  `DoNetDrive.Common` (1.17.0), `DoNetDrive.Core` (2.9.0), `DoNetDrive.Protocol` (2.4.0),
  `DoNetDrive.Protocol.Door` (2.8.0), `DoNetDrive.Protocol.Fingerprint` (2.20.0),
  `DoNetDrive.Protocol.Util` (1.16.0), `DotNetty.Buffers`/`DotNetty.Common`/`DotNetty.Transport`
  (0.7.0). **Já estão versionadas em `HospitalAccess.Gateway/lib/`** (referenciadas via
  `<Reference HintPath>` no `.csproj`, pois não há pacote NuGet do fabricante) — não é preciso
  obtê-las de novo para compilar. Ao atualizar a versão do SDK, substitua os arquivos em `lib/`
  e registre as novas versões aqui.

### Pacotes NuGet (públicos, restauram normalmente)
`Microsoft.EntityFrameworkCore` + `Npgsql.EntityFrameworkCore.PostgreSQL`, `QRCoder`,
`SkiaSharp` + `SkiaSharp.NativeAssets.Linux.NoDependencies` (MIT; o binário nativo traz
libjpeg-turbo/libpng/libwebp — mantenha atualizado, o CI reprova pacote com alerta conhecido;
não voltar ao ImageSharp 3.x/4.x sem revisar a "Six Labors Split License"),
`Microsoft.AspNetCore.Authentication.JwtBearer`,
`Swashbuckle.AspNetCore`, `xunit`.

### Segredos (nunca versionar)
Em desenvolvimento, use `dotnet user-secrets` a partir de `HospitalAccess.Api/`:
```bash
dotnet user-secrets init
dotnet user-secrets set "ConnectionStrings:Postgres" "Host=localhost;Database=hospital_access;Username=app;Password=..."
dotnet user-secrets set "Jwt:Key" "<32+ bytes aleatórios>"
dotnet user-secrets set "Seed:AdminUsername" "admin"
dotnet user-secrets set "Seed:AdminPassword" "<senha forte, trocar após o primeiro login>"
```
Em produção, use variáveis de ambiente ou um cofre de segredos (Key Vault, etc.) — nunca
`appsettings.json` versionado. Veja `appsettings.example.json` para as chaves esperadas,
incluindo a seção **`Device`** (`DefaultApiPassword` — senha global do painel web usada quando
o controlador não tem override —, `LoginPath`, `TimeoutMs`, `TimeZone`).
Senhas por controlador — de comunicação (`Controller.CommunicationPassword`, SDK) e do painel
web (`Controller.ApiPassword`, HTTP) — ficam no banco **criptografadas em repouso** via
`ValueConverter` de ASP.NET DataProtection; nunca são devolvidas pelas APIs de leitura nem
versionadas.

> ⚠️ **O chaveiro da DataProtection PRECISA ser persistido** num diretório fixo, gravável pelo
> usuário do serviço e **incluído no backup** — padrão `/var/lib/hospitalaccess/dpkeys`,
> configurável por `DataProtection__KeysPath` (ver `Program.cs` e o doc de instalação). Sem isso,
> um restart/redeploy gera chaves novas e as senhas já cifradas ficam **indecifráveis**: o SDK
> passa a rejeitar com `Password Is Error` e é preciso reentrar as senhas. Se o diretório não for
> gravável, **salvar uma senha falha com 500** — o boot loga um aviso `[DataProtection] ATENÇÃO...`.

### Banco de dados
```bash
dotnet tool install --global dotnet-ef
dotnet ef database update --project HospitalAccess.Infrastructure --startup-project HospitalAccess.Api
```

### Rodando
```bash
# Build do front-end React → gera os estáticos em HospitalAccess.Api/wwwroot/
cd HospitalAccess.Web.React && npm ci && npm run build && cd ..

# API (serve a API + o SPA React no mesmo host/porta)
cd HospitalAccess.Api && ASPNETCORE_ENVIRONMENT=Development dotnet run --urls http://localhost:5080
```
Em desenvolvimento do front-end, você também pode rodar o Vite com hot-reload
(`cd HospitalAccess.Web.React && npm run dev`) — ele faz proxy de `/api` para a porta 5080
(ver `vite.config.ts`).
No primeiro boot, se não houver nenhum `StaffUser`, a API cria um admin a partir de
`Seed:AdminUsername`/`Seed:AdminPassword` — troque a senha assim que possível (não há troca de
senha pela UI ainda; via banco/nova rota a implementar).

### Testes
```bash
dotnet test HospitalAccess.Tests/HospitalAccess.Tests.csproj
```

A suíte tem dois grupos. Os **testes de unidade** cobrem a lógica pura extraída (política de
retry, regras de staff, nome de pessoa, heurísticas de sonda, conversão/validação de imagem,
conferência de IP do callback) e rodam sem nenhuma dependência.

Os **testes de integração** (`HospitalAccess.Tests/Integration/`) exercitam a máquina de estado
do `UserSyncService` — quem decide se uma credencial fica ativa ou não em cada porta — contra um
**PostgreSQL de verdade**. Não é preciosismo: o caminho testado usa `ExecuteUpdate`/`ExecuteDelete`,
`nextval` de sequence, índices únicos **parciais** (`HasFilter`) e `xmin` como token de
concorrência — o provider InMemory do EF não implementa nenhum dos quatro, então um teste que
passasse nele não provaria nada sobre produção.

A conexão vem de `HOSPITALACCESS_TEST_DB`. **Sem a variável esses testes são PULADOS** (aparecem
como `Skipped`, nunca aprovados em silêncio); o CI a define via um service container do Postgres.
Para rodar localmente:

```bash
docker run --rm -d -p 5432:5432 -e POSTGRES_PASSWORD=postgres --name ha-test postgres:16
export HOSPITALACCESS_TEST_DB="Host=127.0.0.1;Port=5432;Username=postgres;Password=postgres;Database=postgres"
dotnet test HospitalAccess.Tests/HospitalAccess.Tests.csproj
```

Cada execução cria um banco descartável de nome aleatório e o derruba no fim, então rodar em
paralelo com outra suíte não gera disputa por tabelas.

## O que foi verificado de ponta a ponta neste ambiente de desenvolvimento

> Registro **cronológico** das rodadas de verificação. Os itens que citam telas Blazor
> (`*.razor`, `ApiClient.cs`) são **históricos**: descrevem o front-end antigo, aposentado e
> removido do repositório na migração para React (último item da lista).

- Build completo da solução (0 erros/warnings) e suíte de testes (xunit; hoje 10 arquivos)
  cobrindo QR, classificador de eventos, conversor de imagem, fila de sincronização
  (dedup/rerun/troca de quarto), política de retry/backoff (`SyncRetryPolicyTests`), diff de
  campos de dispositivo (`UserDeviceFieldsTests`), guarda de reentrância (`SingleFlightTests`),
  acesso por grupo, número de cartão de visitante e o **cliente HTTP do painel**
  (`DeviceHttpClientTests`: o hash de login MD5 contra o vetor do sistema de referência, o
  multipart byte-exato — `PeopleJson` sem `Content-Type` e foto `image/jpg` — e a extração do
  `QRCode`).
- **QR do visitante lido do controlador — validado contra hardware real** (seção 5): com a URL e a
  senha do painel web configuradas, o QR baixado abre a porta (confirmação do cliente). A
  integração HTTP em si (login → `content.token` → `GetDetail` vazio → provisiona via multipart
  `People/New` → relê `QRCode` → decodifica `user_id=…_time=…`) também foi exercitada de ponta a
  ponta contra um **servidor FC-8190H simulado**, confirmando que o multipart byte-exato é aceito.
- API rodando contra PostgreSQL real: login JWT, CRUD de controladores (com comandos de
  porta), usuários (com grupo organizacional, cartão Mifare opcional e foto), grupos de
  usuários e visitantes, geração de QR (PNG real, byte-mode), feriados e grade horária
  (com sincronização em massa para todos os controladores), exportação CSV do log de
  acessos e do log de alarmes.
- (Histórico — front-end Blazor, hoje aposentado) Front-end Blazor Server testado num Chromium
  real (Playwright): login → cadastro de
  controlador → comandos de porta (abrir/fechar/manter aberta/trancar/destrancar) → editar
  controlador → descoberta de controladores na rede → tela de detalhes do controlador (abas
  Rede/Relógio/Alarmes/Ajustes Locais/Auditoria/Fotos de Evento, todas navegáveis sem travar
  mesmo com o controlador inacessível) → cadastro de grupo de usuários → cadastro de usuário
  com foto/grupo/porta/cartão → editar/excluir usuário → visitante com QR exibido na tela →
  revogar visitante → feriado e grade horária cadastrados e sincronizados → log de acessos →
  log de alarmes → refresh de página degrada graciosamente para o login (não há crash).
- Corrigido durante o teste end-to-end: `POST/PUT/DELETE /api/users` travava a requisição
  por tempo indefinido quando um controlador associado estava inacessível (a sincronização
  era síncrona). Agora roda em segundo plano — ver item 7 acima.
- Corrigido durante o teste end-to-end (rodada das 8 áreas novas): a tela de detalhes do
  controlador (`ControllerDetail.razor`) ficava presa em "Carregando..." indefinidamente —
  não travada de verdade, mas sem re-renderizar — porque o Blazor só atualiza a UI depois que
  `OnInitializedAsync` termina por completo, e a segunda chamada (`SelectTabAsync`) podia
  levar dezenas de segundos contra um controlador inacessível. Corrigido com um
  `StateHasChanged()` explícito logo após o primeiro `await`, para mostrar cabeçalho/abas
  imediatamente enquanto os dados de cada aba carregam (ou falham) em segundo plano.
- Corrigido durante o mesmo teste: o Blazor `InputNumber<T>` **não suporta `byte`** como tipo
  genérico ("The type 'System.Byte' is not a supported numeric type") — derruba o circuito
  inteiro com exceção não tratada. Afetava os campos `Index`/`HolidayType` de `Holidays.razor`
  e `Tentativas` (config. de alarme) de `ControllerDetail.razor`; trocados para `int` no
  modelo de formulário, convertendo para `byte` só ao montar a requisição.
- Gateway: `dotnet build` compila contra as DLLs reais do SDK (todas as assinaturas
  usadas existem e batem com a engenharia reversa do IL/`monodis`); uma chamada de teste de
  conexão contra um IP inexistente confirmou que o timeout/retry funciona e a API não
  derruba — devolve 502 controlado. **Não foi possível testar contra um 8190H físico** (não
  há um na rede deste ambiente) — isso é o item mais importante a validar ao ligar o primeiro
  controlador real (ver caveat da seção 2 acima), especialmente a descoberta por broadcast
  UDP (item 9) que usa um padrão de comando diferente do resto do gateway.
- Interface modernizada (paleta indigo/slate, tipografia system-ui, cards com sombra sutil,
  tela de login em card centralizado, menu lateral escuro reorganizado em seções) e filtro de
  busca adicionado em todas as listas (Controladores, Usuários, Grupos, Visitantes, Feriados,
  Grade Horária) — client-side, já que essas listas são de porte modesto (dezenas de itens).
  Log de Acessos e Log de Alarmes ganharam os filtros adicionais que a API já suportava
  (usuário, controlador, método/tipo) mas a tela ainda não expunha.
- Corrigido nessa rodada: enums (`AccessMethod`, `AlarmKind`, `SyncState`) serializavam como
  número no JSON da API (padrão do `System.Text.Json`), mas os DTOs do front-end já assumiam
  representação em texto (`string Method`, `string Kind`) — um `JsonStringEnumConverter`
  global (`Program.cs`) resolve; validado inserindo linhas de teste direto no banco e
  conferindo que `/api/accesslog` e `/api/alarmevents` devolvem `"method": "Face"` /
  `"kind": "Fire"` (texto) e que as telas renderizam sem exceção.
- Corrigido: em produção (`ASPNETCORE_ENVIRONMENT=Production`, sem `UseExceptionHandler`), uma
  exceção não tratada em qualquer endpoint resultava em resposta 500 com corpo **vazio** — o
  front-end exibia uma caixa de erro vermelha sem nenhuma mensagem. Adicionado middleware
  global de tratamento de exceções (`Program.cs`) que sempre devolve uma mensagem legível
  (409 com mensagem específica para violação de índice único, 500 com o texto da exceção nos
  demais casos — aceitável aqui por ser uma ferramenta interna sempre atrás de autenticação).
  Validado rodando a API em modo Production e reproduzindo SN duplicado e falha de banco.
- Corrigido: **bug de dados pré-existente** encontrado durante a investigação acima — editar um
  usuário, um grupo (portas padrão) ou uma grade horária já existente para *adicionar* um item
  novo a uma coleção (`AccessPermission`, `GroupControllerDefault`, `TimeGroupSegment`) lançava
  `DbUpdateConcurrencyException` ("expected 1 row, actually affected 0") e gerava UPDATE em vez
  de INSERT. Causa: essas entidades têm PK GUID preenchida no inicializador (`Guid.NewGuid()`);
  ao adicionar via `colecaoJaRastreada.Add(new Entidade{...})` em vez de `_db.Set.Add(...)`, o
  EF Core interpreta a chave já preenchida como "entidade existente" e marca como `Modified`.
  Corrigido nos três pontos usando `_db.<DbSet>.Add(...)` com a FK setada explicitamente.
  Validado com curl (antes/depois) e Playwright.
- Implementado: grupo de usuários agora tem **portas padrão** (`GroupControllerDefault`,
  gerenciadas em `UserGroups.razor`). Ao escolher um grupo no cadastro/edição de usuário
  (`Users.razor`), as portas padrão do grupo são pré-marcadas automaticamente — o admin ainda
  pode adicionar ou remover portas individualmente antes de salvar (não é uma restrição
  imposta pelo servidor, só uma conveniência de preenchimento). Validado com Playwright.
- Migrada **toda a interface para React** (`HospitalAccess.Web.React/`), servida pela
  **própria `HospitalAccess.Api`** no mesmo processo/porta (`npm run build` gera os
  estáticos em `HospitalAccess.Api/wwwroot/`; ver `app.UseStaticFiles()` +
  `app.MapFallbackToFile()` em `Program.cs`). Todas as telas do Blazor têm equivalente:
  Controladores (+ detalhe com as 6 abas), Usuários (histórico/revogar/reativar/RBAC),
  Grupos (portas padrão), Visitantes (QR), Feriados, Grade Horária, Log de Acessos e Log
  de Alarmes (paginação/filtros/CSV), além do painel de status, emergência e configurações.
  A sessão (JWT em `localStorage`) sobrevive a um F5. **O front-end Blazor (`HospitalAccess.Web`)
  foi aposentado e removido do repositório** — o React é o único front-end.

## Troubleshooting: `CommandStatus_Timeout` com o aparelho "online"

O ping/painel responder **não** garante que o protocolo binário responda. O 8190H **descarta em
silêncio** qualquer quadro cujo SN ou senha de comunicação não batam com os dele (não devolve
erro — vira timeout do nosso lado). Cheque nesta ordem:

1. **IP certo?** Aparelho em DHCP pode ter trocado de IP (fixe IP/reserva no roteador). O ping
   "online" pode estar vindo de OUTRA máquina que herdou o IP antigo.
2. **Porta** do cadastro = porta do protocolo configurada no aparelho (tela de rede dele).
3. **SN (16 dígitos) e senha de comunicação** exatamente iguais aos do aparelho — errados =
   timeout silencioso, não mensagem de erro.
4. **"Testar conexão"** na tela do controlador faz um `ReadSN` real (e ignora o disjuntor).
5. **Aparelho degradado** (lento a ponto de nem o painel web local abrir): reboot/firmware — é
   problema do dispositivo. Enquanto isso, o **disjuntor por controlador** abre após 3 falhas
   consecutivas (cooldown exponencial 1→15 min; badge "protocolo em espera" no painel) para não
   martelar o aparelho doente; um "Testar conexão" bem-sucedido fecha o circuito na hora. Para
   aparelhos cronicamente lentos, suba o `TimeoutMs` do cadastro (o upload de face já usa piso
   de 15 s).
   **Porta que vai ficar fora do ar por dias** (à espera de conserto): coloque-a em
   **modo manutenção** — aba *Manutenção* da página de detalhes, com um motivo opcional. Veja o
   que acontece em cada caso:
   - **Pausado sem tocar o aparelho:** monitoramento, coleta de registros, cadastros e remoções.
     Os cadastros e remoções ficam como pendentes, com a mensagem "Porta em manutenção desde…".
   - **Continua funcionando:** o health-check por ping/TCP (é como o painel mostra
     "responde à rede" quando ela volta) e os comandos manuais da tela.
   - **Fora dos alertas:** a porta não conta como offline e não acende a faixa de pendências.
   - **Bloqueado:** a resincronização forçada, porque apagaria o aparelho e adiaria todos os
     reenvios.
   - **Na saída:** a tabela de grades de horário é reenviada primeiro e tudo o que ficou
     esperando volta para a fila na hora.
   - **Depois da saída:** rode a **Auditoria** daquela porta. A remoção de um usuário *excluído*
     (não só revogado) durante a manutenção não deixa registro para repetir, e a auditoria
     mostra e remove do aparelho quem não existe mais no sistema.
   - **Auditoria do sistema:** entrada e saída ficam registradas, com o usuário. Motivo: em
     nov/2026 o Quarto 9, morto por semanas, consumia sozinho 20% de todo o tempo de comunicação.
6. **Divergência de cadastro** (auditoria acusa usuários faltando apesar de "Synced"): use o
   botão **"Auditar usuários em todos"** na tela de Controladores para varrer todos os
   aparelhos de uma vez — cada faltante aparece com nome/código e botão **"Resincronizar"**
   individual; a aba Auditoria da página de detalhes mantém o **"Reparar divergências"** que
   re-envia todos os faltantes daquele aparelho de uma vez (voltam a Pending e entram na fila).
7. **Aviso "Health-check caiu no TCP connect da porta do SDK"**: a sonda de presença esgotou os
   caminhos neutros (ping ICMP falhou e não há painel HTTP para testar) e está usando a porta
   do protocolo como último recurso — funciona, mas abre/derruba uma conexão no canal do
   protocolo a cada ciclo. Saída: liberar ICMP até o aparelho **ou** preencher o `ApiBaseUrl`
   dele (ex.: `http://192.168.19.197`); depois, desligue `HealthCheck:AllowSdkPortFallback`
   no appsettings. O aviso sai uma vez por controlador a cada subida do serviço.
8. **IP que muda sozinho / MAC aleatório**: os 8190H usam MAC ALEATÓRIO que muda a cada
   reinício — reserva DHCP por MAC (UniFi etc.) não segura o IP. Prática recomendada:
   **IP estático no próprio aparelho** — aba Rede da página de detalhes, botão **"Fixar IP
   atual (desligar DHCP)"** (ou desmarcando "Obter IP automaticamente"); gravar um IP novo
   pela aba já atualiza o cadastro junto. Rede de segurança: se um aparelho "sumir" porque o
   IP trocou, o health-check roda uma varredura UDP e **relocaliza pelo SN** sozinho
   (`HealthCheck:AutoRelocateBySn`, 1 varredura a cada `RelocateScanMinutes` no máximo);
   também dá para forçar pelo botão **"Relocalizar por SN"** no modal Controlar. Limite
   físico: broadcast UDP não cruza VLAN — o servidor precisa estar na mesma L2 dos
   aparelhos. Todas as varreduras ("Detectar SN", "Descobrir", relocalização) testam as
   portas UDP **8101** (padrão de fábrica, a que o demo oficial usa) e **60000** (legado)
   e mesclam os resultados — aparelho recém-tirado da caixa aparece sem configurar nada.
8. **Visitante revogado/excluído e a contagem do aparelho**: a remoção usa DOIS canais — o
   painel HTTP (`People/Delete`, validado em hardware: remove pessoa+QR; só onde há
   `ApiBaseUrl`) e o SDK (`DeletePerson`, **verificado**: falha reportada pelo aparelho vira
   `Failed` + backoff em vez de "Revogado" de mentira). A auditoria considera "esperados"
   apenas usuários ATIVOS — revogado que ainda apareça na enumeração do aparelho é listado em
   **"Extra no dispositivo"** (com botão de excluir). Se a contagem do aparelho não cair
   mesmo com o delete confirmado e sem "Extra" na auditoria, o contador é interno do
   firmware (não reflete a enumeração real) — confira a lista de pessoas no painel web do
   próprio aparelho e considere um reboot.

## Limitações conhecidas / próximos passos
- **Backup**: a rotina automática cobre banco + chaveiro, mas o destino é um diretório local
  (`Backup:Directory`) — a cópia para fora do servidor (rsync/objeto/fita) continua sendo
  responsabilidade da infraestrutura, e a restauração precisa ser TESTADA periodicamente.
- **Exportação em PDF** do log de acessos: não implementada (só CSV). Toda biblioteca PDF
  popular para .NET tem alguma pegada de licença para uma organização do porte de um
  hospital (QuestPDF Community tem teto de receita, iText é AGPL/comercial); ficou como
  decisão em aberto — ver `AccessLogController.Export`.
- **Front-end único (React)**: o Blazor foi aposentado. Ainda não há suíte de teste de
  front-end automatizada para o React (o CI faz lint + build + typecheck; a validação de fluxo
  é manual). Os arquivos de referência do fabricante ficam em `vendor/` (fora do build).
- **Autoatendimento de senha**: o Admin cadastra operadores, muda cargo e redefine senha pela
  tela **Usuários do Sistema** (`StaffUsersController` + `SystemUsersPage`, ver a seção
  "Configurações pela tela e usuários do sistema"), mas o próprio usuário **não** tem como trocar
  a própria senha — depende de um Admin redefinir. Também não há política de força de senha,
  bloqueio após N tentativas nem expiração; hoje só existe o rate limit por IP no login.
- **Integração HIS/AD**: fora de escopo por pedido explícito — não implementada.
- **Modelo de validação do QR pelo hardware** (item 5): **resolvido na prática** — o QR é
  cunhado e validado pelo próprio controlador (nós só lemos/provisionamos via HTTP) e abre a porta
  em hardware real. Como o `time` (microssegundos) é definido pelo aparelho, um `user_id` não é
  forjável sem esse valor exato. Fica em aberto apenas o detalhe de qual janela de validade/replay
  o firmware aplica ao `time` — irrelevante para o fluxo atual, já que a validade operacional é
  controlada pelo nosso `ValidUntil` (enviado como `ExpirationDate`).
- **Dependência da API HTTP do painel** para o QR: só funciona em controladores com
  `ApiBaseUrl` + senha do painel configuradas. Sem isso, o download do QR responde 422 e a
  recepção cai no fallback manual (`qrcode/render`). O phone-home (`/note/insertNoteFace`) exige
  configurar o controlador em modo "phone home" apontando para a URL da API — ainda não validado
  contra hardware físico.
- **Melhorias de produto** mapeadas contra o ZKBio CVAccess 4.0 em
  [`docs/comparativo-zkbio-melhorias.md`](docs/comparativo-zkbio-melhorias.md) — próxima onda
  sugerida: Áreas/zonas → Níveis de Acesso reutilizáveis → relatórios de auditoria de permissão.
- **Descoberta por broadcast UDP** (item 9): implementada mas não validada contra hardware
  real — é um padrão de comando (multi-resposta) diferente do restante do gateway.
- **Ajustes locais "não perturbe", clima e indicador de limpeza**: sem classe correspondente
  no SDK disponível (item 9) — não implementados.
- **Cartões Mifare**: só o número do cartão é gravado (`Person.CardData`); a estrutura
  completa de setor (Apêndices 10-13) não é abstraída pelo SDK e exigiria um leitor/gravador
  de cartão dedicado (item 9).
- **Foto do evento**: a correlação foto↔registro é por ordem cronológica, não por um
  identificador explícito (o SDK grava os arquivos em disco com um nome não documentado no
  material de referência disponível) — ver item 9.
