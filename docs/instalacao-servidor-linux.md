# Instalação em servidor Linux (produção)

Passo a passo para colocar a `HospitalAccess.Api` rodando em um servidor Linux
on-premise como serviço systemd atrás de um reverse proxy Nginx. A **API serve também
o front-end React** (SPA em `wwwroot/`) no mesmo processo/porta — há um único serviço a
gerenciar. Os comandos abaixo assumem **Ubuntu/Debian**; nas notas de cada seção há o
equivalente para RHEL/Rocky/Alma quando ele muda.

> O front-end é um SPA React estático servido pela própria API — não há um segundo
> serviço nem necessidade de WebSocket/SignalR.

---

## 1. Pré-requisitos do servidor

- Ubuntu 22.04/24.04 (ou Debian 12) com acesso root/sudo.
- Rede: o servidor precisa alcançar por TCP/IP o IP:porta de cada um dos 30
  controladores 8190H (normalmente a mesma VLAN/rede predial de controle de acesso).
- Um domínio ou IP interno para o hospital acessar o front-end (ex.: `acesso.hospital.local`).

## 2. Instalar o .NET 10 (ASP.NET Core Runtime)

Em produção só é necessário o **runtime** (não o SDK completo) — mais leve e com
menos superfície de ataque:

```bash
sudo apt-get update
sudo apt-get install -y aspnetcore-runtime-10.0
dotnet --list-runtimes   # confirme Microsoft.AspNetCore.App 10.x e Microsoft.NETCore.App 10.x
```

> **RHEL/Rocky/Alma**: `sudo dnf install aspnetcore-runtime-10.0` (repositório da Microsoft
> precisa estar habilitado — veja https://learn.microsoft.com/dotnet/core/install/linux).

Se o pacote não existir no mirror da distribuição, use o script oficial da Microsoft:
```bash
curl -sSL https://dot.net/v1/dotnet-install.sh -o dotnet-install.sh
sudo bash dotnet-install.sh --channel 8.0 --runtime aspnetcore --install-dir /usr/share/dotnet
sudo ln -sf /usr/share/dotnet/dotnet /usr/bin/dotnet
```

## 3. Instalar e preparar o PostgreSQL

```bash
sudo apt-get install -y postgresql
sudo systemctl enable --now postgresql

sudo -u postgres psql -c "CREATE ROLE app WITH LOGIN PASSWORD 'TROQUE_ESTA_SENHA';"
sudo -u postgres psql -c "CREATE DATABASE hospital_access OWNER app;"
```
Anote a senha — ela vai para o arquivo de ambiente da API na seção 6, nunca em código.

## 4. Publicar a aplicação (build de Release)

Em uma máquina de build (pode ser o próprio servidor, se tiver o **SDK** .NET e o
**Node 22** instalados, ou uma esteira de CI) com o código deste repositório:

```bash
git clone <url-do-repositorio> HospitalAccess
cd HospitalAccess

# 1) Build do front-end React → gera os estáticos em HospitalAccess.Api/wwwroot/
cd HospitalAccess.Web.React && npm ci && npm run build && cd ..

# 2) Publish da API (empacota também o wwwroot/ com o SPA já buildado)
dotnet publish HospitalAccess.Api/HospitalAccess.Api.csproj -c Release -r linux-x64 --self-contained false -o /tmp/publish/api
```
O `-r linux-x64` leva só o binário nativo de imagem (SkiaSharp) do servidor: sem ele, a
publicação carrega o de todas as plataformas — ~450 MB em vez de ~25 MB, quase tudo símbolos
de depuração de Windows. `--self-contained false` mantém o uso do runtime .NET instalado no
servidor (passo 3). Servidor ARM: troque por `linux-arm64`.
As DLLs do SDK do fabricante (`HospitalAccess.Gateway/lib/*.dll`) já estão versionadas
no repositório e são copiadas automaticamente para a pasta de publicação — não precisa
de nenhum passo extra para elas.

Copie o diretório publicado para o servidor (`scp`/`rsync`) em, por exemplo:
```bash
sudo mkdir -p /opt/hospitalaccess/api
sudo rsync -a /tmp/publish/api/  servidor:/opt/hospitalaccess/api/
```

## 5. Criar um usuário de sistema dedicado

Nunca rode os serviços como root:
```bash
sudo useradd --system --no-create-home --shell /usr/sbin/nologin hospitalaccess
sudo chown -R hospitalaccess:hospitalaccess /opt/hospitalaccess
```

## 6. Configurar os segredos (fora do código, nunca versionados)

```bash
sudo mkdir -p /etc/hospitalaccess
sudo touch /etc/hospitalaccess/api.env
sudo chown root:hospitalaccess /etc/hospitalaccess/*.env
sudo chmod 640 /etc/hospitalaccess/*.env
```

`/etc/hospitalaccess/api.env`:
```
ASPNETCORE_ENVIRONMENT=Production
ASPNETCORE_URLS=http://127.0.0.1:5080
ConnectionStrings__Postgres=Host=localhost;Database=hospital_access;Username=app;Password=TROQUE_ESTA_SENHA
Jwt__Key=<gere com: openssl rand -base64 48>
Jwt__Issuer=HospitalAccess
Jwt__Audience=HospitalAccess
Seed__AdminUsername=admin
Seed__AdminPassword=<senha forte só para o primeiro login>
```

> `Jwt__Key` deve ter **pelo menos 32 bytes** — a API recusa subir com uma chave menor.
>
> ⚠️ **DataProtection (crítico):** as senhas dos controladores (comunicação e painel web) são
> criptografadas em repouso via DataProtection. O **chaveiro precisa ser persistido num diretório
> fixo** — o padrão é `/var/lib/hospitalaccess/dpkeys` (configurável por `DataProtection__KeysPath`).
> Como o usuário do serviço é `--no-create-home`, **não** dá para confiar no `$HOME`: sem o
> diretório persistido, todo reinício/atualização gera chaves novas e as senhas já cifradas ficam
> **indecifráveis** (o SDK passa a rejeitar com "Password Is Error" e é preciso reentrar as senhas).
> A unidade systemd abaixo cria e mantém esse diretório via `StateDirectory=hospitalaccess`.
> **Inclua `/var/lib/hospitalaccess` no backup.** Em cluster/múltiplas instâncias, aponte o
> `DataProtection__KeysPath` para um store compartilhado.

A API escuta só em `127.0.0.1:5080` (loopback) e serve tanto os endpoints quanto o SPA
React — o Nginx é o único ponto exposto à rede do hospital (seção 8).

## 7. Migrar o banco de dados

A partir da pasta publicada da API (ou de uma máquina com o SDK e o código-fonte):
```bash
# opção A: com o SDK completo e o código-fonte (gera o SQL a partir das Migrations)
dotnet tool install --global dotnet-ef
dotnet ef database update --project HospitalAccess.Infrastructure --startup-project HospitalAccess.Api \
  --connection "Host=localhost;Database=hospital_access;Username=app;Password=TROQUE_ESTA_SENHA"
```
Isso cria as tabelas (`Users`, `Controllers`, `Permissions`, `SyncStatuses`,
`AccessLogs`, `AlarmEvents`, `StaffUsers`, `SystemSettings` etc.) e índices. O primeiro
`StaffUser` (admin) é criado automaticamente no primeiro boot da API, a partir de
`Seed:AdminUsername`/`Seed:AdminPassword`.

> Em produção sem SDK/código-fonte no servidor, prefira aplicar um **script SQL idempotente**
> ou um **bundle de migração** gerados na máquina de build — ver a seção "Atualizando uma
> versão nova" mais abaixo.

## 8. Criar os serviços systemd

`/etc/systemd/system/hospitalaccess-api.service`:
```ini
[Unit]
Description=HospitalAccess API
After=network.target postgresql.service

[Service]
Type=simple
WorkingDirectory=/opt/hospitalaccess/api
ExecStart=/usr/bin/dotnet /opt/hospitalaccess/api/HospitalAccess.Api.dll
Restart=on-failure
RestartSec=5
EnvironmentFile=/etc/hospitalaccess/api.env
User=hospitalaccess
Group=hospitalaccess
# Cria/mantém /var/lib/hospitalaccess (dono = usuário do serviço) para o chaveiro da DataProtection
# persistir entre reinícios/atualizações. Sem isto, as senhas cifradas dos controladores quebram.
StateDirectory=hospitalaccess
SyslogIdentifier=hospitalaccess-api

[Install]
WantedBy=multi-user.target
```

Há **um único serviço** — a API já serve o front-end React. Ativar e subir:
```bash
sudo systemctl daemon-reload
sudo systemctl enable --now hospitalaccess-api
sudo systemctl status hospitalaccess-api --no-pager
```

Ver logs em tempo real (`journalctl` — não há arquivo de log separado, o systemd
já centraliza tudo via `SyslogIdentifier`):
```bash
journalctl -u hospitalaccess-api -f
```

Teste local antes de mexer no Nginx:
```bash
curl -s -X POST http://127.0.0.1:5080/api/auth/login \
  -H "Content-Type: application/json" \
  -d '{"username":"admin","password":"<a senha do Seed:AdminPassword>"}'
# deve devolver {"token":"...","role":"Admin"}
```

## 9. Nginx como reverse proxy

A API (que serve tanto os endpoints quanto o SPA React) fica só em `127.0.0.1:5080`; o
Nginx é o único ponto exposto à rede do hospital e encaminha tudo para ela.

```bash
sudo apt-get install -y nginx
```

`/etc/nginx/sites-available/hospitalaccess`:
```nginx
server {
    listen 80;
    server_name acesso.hospital.local;

    # O cadastro de usuário envia a foto de face (JPEG bruto do celular pode ter vários MB;
    # a API reduz para <=120 KB no servidor). O padrão do Nginx é só 1 MB — sem esta linha,
    # o upload é rejeitado com "413 Request Entity Too Large" antes de chegar na API.
    # A API aceita até 10 MB ([RequestSizeLimit] no UsersController); 12m deixa uma folga.
    client_max_body_size 12m;

    location / {
        proxy_pass         http://127.0.0.1:5080;
        proxy_http_version 1.1;
        proxy_set_header   Host $host;
        proxy_set_header   X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header   X-Forwarded-Proto $scheme;
        proxy_read_timeout 100s;
    }
}
```

```bash
sudo rm -f /etc/nginx/sites-enabled/default
sudo ln -s /etc/nginx/sites-available/hospitalaccess /etc/nginx/sites-enabled/hospitalaccess
sudo nginx -t
sudo systemctl enable --now nginx
sudo systemctl reload nginx
```

### HTTPS (recomendado sempre, mesmo dentro da rede do hospital)
Com domínio interno resolvendo e porta 443 liberada, o jeito mais simples é o
Certbot (Let's Encrypt, se o servidor tiver saída para a internet) ou, mais comum em
rede hospitalar fechada, um certificado emitido pela CA interna do hospital instalado
manualmente com um bloco `listen 443 ssl;` + `ssl_certificate`/`ssl_certificate_key`
apontando para os arquivos da CA interna. Fale com o time de TI/segurança do hospital
sobre qual CA usar antes de gerar os certificados.

## 10. Firewall

Libere só o necessário:
```bash
sudo ufw allow 80/tcp     # ou 443/tcp se já configurou HTTPS
# Se houver firewall ENTRE o servidor e a VLAN dos controladores, libere a saída do servidor
# para a porta TCP configurada em cada controlador (campo "Porta" do cadastro — não há um
# padrão fixo; use a porta que os aparelhos foram configurados para escutar) e, se usar a
# integração HTTP do painel (ApiBaseUrl/QR), também a porta do painel web (80/443 do aparelho).
sudo ufw enable
```
A porta 5080 (API) deve ficar **fechada** para fora do próprio servidor — só o Nginx
(porta 80/443) deve ser alcançável pela rede do hospital. Não abra a porta da API para
a LAN geral.

Se usar o modo "aparelho chama o servidor" (`PhoneHome__Enabled=true`), libere a porta dele
(padrão 8000) **somente para a sub-rede dos aparelhos** — nunca para a LAN geral:
```bash
sudo ufw allow from 192.168.19.0/24 to any port 8000 proto tcp
```
Ver `docs/piloto-phone-home.md`.

## 11. Cadastrar os controladores

Com tudo no ar, acesse `http://acesso.hospital.local/`, faça login com o admin do
seed, e cadastre os 30 controladores em **Controladores** (IP, porta, SN de 16
dígitos, senha de comunicação, modo de conexão). Cada controlador **é** a porta. Use o
botão **"Testar conexão"** para confirmar que o servidor alcança o dispositivo por TCP
antes de cadastrar usuários nele — isso chama `ReadSN` de verdade no controlador.

⚠️ Ao ligar o **primeiro** controlador real, valide os caveats do `README.md`: o modo
de conexão (TCP client vs phone-home), a chegada do push em tempo real (`BeginWatch`/
`TransactionMessage`) e o cadastro de visitante com validade nativa — os itens mais
importantes a confirmar com hardware físico.

## 11b. TV dos quartos (opcional)

Só se o hospital usa o **painel de TV dos leitos** — ver a tela do quarto e relogar os serviços
de streaming sem entrar nele. Passo a passo completo em
[`painel-tv-leitos.md`](painel-tv-leitos.md).

```bash
sudo apt-get install -y android-tools-adb
adb version
```

Cada stick precisa **autorizar a chave deste servidor uma vez**, na bancada, antes de subir para
o quarto — e de novo se o aparelho for resetado de fábrica. Depois disso, cadastre o IP em
**Controladores → (o leito) → IP da TV do quarto**.

⚠️ **A porta 5555 dos sticks dá controle total do aparelho a qualquer máquina da mesma rede.**
Se a faixa dos quartos for alcançável pela rede de visitantes, segregue a VLAN antes de colocar
o painel em uso. Não é melhoria futura: é pré-requisito.

## 12. Backups

O sistema **já faz a cópia sozinho** (`BackupBackgroundService`, ligado por padrão): roda na
subida e a cada `Backup:IntervalHours`, gerando um zip com o `pg_dump` do banco, o **chaveiro da
DataProtection** e um `LEIA-ME.txt` com o procedimento de restauração. Não é preciso montar cron
próprio — e não se deve, porque um `pg_dump` avulso **não leva as chaves**.

Pré-requisito e permissões:

```bash
# pg_dump precisa existir no servidor (o guia instala só o runtime do .NET, não o cliente do PG)
sudo apt-get install -y postgresql-client

# Diretório das cópias, do usuário do serviço. Aponte para disco/volume SEPARADO do banco:
# cópia no mesmo disco não protege contra a falha mais comum.
sudo install -d -o hospitalaccess -g hospitalaccess /var/lib/hospitalaccess/backups
```

Ajustes por variável de ambiente em `/etc/hospitalaccess/api.env` (a aplicação não lê
arquivos JSON de `/etc`): `Backup__Directory`, `Backup__IntervalHours`,
`Backup__RetentionDays`, `Backup__MaxFiles`.

O Admin lista, **gera na hora, baixa e remove** pela tela **Configurações → Cópias de segurança**.

> ⚠️ **O que o sistema NÃO faz**: levar a cópia para fora do servidor. Um backup que mora no
> mesmo host não sobrevive à perda do host. Configure a sincronização para destino externo —
> por exemplo, um cron que só copia o que já foi gerado:
> ```bash
> # /etc/cron.d/hospitalaccess-backup-offsite
> 0 4 * * * root rsync -a --delete /var/lib/hospitalaccess/backups/ backup@nas:/hospitalaccess/
> ```
>
> ⚠️ O arquivo contém **dados pessoais (nomes, documentos, fotos de rosto) e as chaves de
> criptografia**. O destino externo precisa do mesmo nível de controle de acesso do servidor.

> **TESTE A RESTAURAÇÃO periodicamente** — o `LEIA-ME.txt` dentro do zip traz o passo a passo,
> incluindo a conferência final: abrir um controlador e usar "Testar conexão". Se a senha do
> aparelho for aceita, o chaveiro voltou corretamente. Cópia que nunca foi restaurada é uma
> esperança, não um backup.

## 13. Atualizando uma versão nova

O servidor de produção só tem os binários publicados, não o código-fonte nem o `dotnet-ef`,
então **não** rode `dotnet ef database update` lá. Gere o artefato de migração na máquina de
build e aplique-o no servidor. Duas opções:

**a) Script SQL idempotente** (aplicável com `psql`, sem .NET no servidor):
```bash
# Na máquina de build (com o SDK e o dotnet-ef):
dotnet ef migrations script --idempotent \
  --project HospitalAccess.Infrastructure --startup-project HospitalAccess.Api \
  -o migracao.sql
# No servidor, dentro de uma janela de manutenção e após backup — ver "Rodando o psql" abaixo:
psql "host=localhost port=5432 dbname=hospital_access user=app" -f migracao.sql
```

> **Rodando o psql.** Use os MESMOS dados da aplicação, que estão em
> `ConnectionStrings__Postgres` no `/etc/hospitalaccess/api.env`:
> ```bash
> sudo grep ConnectionStrings__Postgres /etc/hospitalaccess/api.env
> # ex.: Host=localhost;Port=5432;Database=hospital_access;Username=app;Password=...
> ```
> O `psql` **não** aceita esse formato (`Chave=valor;`): monte no formato dele, com espaços —
> `host=… port=… dbname=… user=…` (sem `Port=` na string da aplicação, a porta é 5432) — e digite
> a senha quando pedir. Use `host=localhost` (TCP): sem ele o `psql` vai pelo socket local e tenta
> entrar com o seu usuário do Linux (`FATAL: role "<seu usuário>" does not exist`). Rode com o
> usuário da aplicação (dono das tabelas), não com o `postgres` — uma migration que crie tabela
> nova a deixaria com dono `postgres` e a aplicação sem acesso a ela.

**b) Bundle de migração** (executável autônomo, não precisa do SDK no servidor):
```bash
# Na máquina de build:
dotnet ef migrations bundle --self-contained -r linux-x64 \
  --project HospitalAccess.Infrastructure --startup-project HospitalAccess.Api \
  -o efbundle
# No servidor:
./efbundle --connection "<o valor de ConnectionStrings__Postgres do api.env, como está>"
```

Fluxo completo da atualização:

**1. Na máquina de build** (pode ser o próprio servidor, se tiver o SDK .NET 10 e o Node 22):
```bash
cd HospitalAccess && git checkout main && git pull
cd HospitalAccess.Web.React && npm ci && npm run build && cd ..
rm -rf /tmp/publish/api
dotnet publish HospitalAccess.Api/HospitalAccess.Api.csproj -c Release -r linux-x64 --self-contained false -o /tmp/publish/api
# Se a versão trouxer migration nova, gere aqui o migracao.sql (opção a, acima).
```

**2. No servidor**, numa janela de manutenção:
```bash
# Cópia de segurança do banco: Configurações → Cópias de segurança → "Gerar agora"
# (ou pg_dump) ANTES de qualquer migration.

sudo systemctl stop hospitalaccess-api

# Guarda a versão em uso para a volta rápida (passo 4).
sudo rm -rf /opt/hospitalaccess/api.anterior
sudo cp -a /opt/hospitalaccess/api /opt/hospitalaccess/api.anterior

# Copia a nova por cima. SEM --delete: um arquivo local que exista na pasta (ex.: um
# appsettings.Production.json) seria apagado.
sudo rsync -a /tmp/publish/api/ /opt/hospitalaccess/api/     # de outra máquina: build:/tmp/publish/api/
sudo chown -R hospitalaccess:hospitalaccess /opt/hospitalaccess/api

# Só se houver migration nova (dados de conexão: ver "Rodando o psql", acima):
# psql "host=localhost port=5432 dbname=hospital_access user=app" -f migracao.sql

sudo systemctl start hospitalaccess-api
```

**3. Verificação:**
```bash
# migrations aplicadas (as mais recentes no topo):
psql "host=localhost port=5432 dbname=hospital_access user=app" \
  -c 'select "MigrationId" from "__EFMigrationsHistory" order by 1 desc limit 3;'
systemctl status hospitalaccess-api --no-pager            # active (running)
journalctl -u hospitalaccess-api -n 100 --no-pager | grep -iE "DESATUALIZADO|fail|crit|exception"
ldd /opt/hospitalaccess/api/libSkiaSharp.so | grep "not found"   # nada = biblioteca de imagem ok
```
E na tela: login, *Configurações → prévia da tela de boas-vindas* (exercita a biblioteca de
imagem) e um cadastro com foto.

**4. Volta rápida**, se algo der errado (vale para versão SEM migration; com migration,
restaure também o banco a partir da cópia do passo 2):
```bash
sudo systemctl stop hospitalaccess-api
sudo rm -rf /opt/hospitalaccess/api.falhou && sudo mv /opt/hospitalaccess/api /opt/hospitalaccess/api.falhou
sudo mv /opt/hospitalaccess/api.anterior /opt/hospitalaccess/api
sudo systemctl start hospitalaccess-api
```

> **Se a migração for esquecida**: o serviço sobe mesmo assim, mas loga um ERRO destacado no
> startup ("BANCO DESATUALIZADO: migration(s) pendente(s): …") e o painel mostra uma faixa
> vermelha com o nome da migration e a instrução desta seção. As telas que tocam as
> tabelas/colunas das migrations pendentes respondem com a mensagem **"O banco de dados está
> DESATUALIZADO para esta versão do sistema — falta aplicar: `<migration>`"**, apontando esta
> seção (nos logs, o erro cru é `42703 column ... does not exist`). O script idempotente
> (opção a) é seguro de re-rodar — ele aplica apenas o que falta.

### Notas da versão de 2026-12 (manutenção por porta, reboot remoto, phone-home)

- **Migrations novas:** `ControllerMaintenance` e `AddEventChannel`. Ambas só **acrescentam
  colunas** (anuláveis ou com valor padrão), então a volta rápida do passo 4 funciona sem
  restaurar o banco: a versão anterior ignora as colunas a mais.
- **Configuração nova, toda opcional:** `PhoneHome__*` (desligado por padrão: sem mexer no
  `api.env`, nada muda no comportamento) e `Device__RestrictCallbackToPilotControllers`
  (desligado). Para ligar o phone-home, siga `docs/piloto-phone-home.md`.
- **Verificação extra:** em *Controladores → (porta) → aba Manutenção* aparecem "Reiniciar
  controlador" e o modo manutenção; na aba Rede, o painel "Aparelho chama o servidor".

## Checklist rápido de verificação pós-instalação
- [ ] `systemctl status hospitalaccess-api` — `active (running)`.
- [ ] `curl -s http://127.0.0.1:5080/api/auth/login -X POST -H "Content-Type: application/json" -d '{"username":"admin","password":"..."}'` devolve um token.
- [ ] `curl -I http://localhost/` através do Nginx devolve `200` (o SPA React é servido pela API).
- [ ] Login pela UI funciona e a navegação entre páginas funciona.
- [ ] "Testar conexão" em um controlador cadastrado com IP real devolve o SN do
      dispositivo.
- [ ] Trocar a senha do admin do seed (via banco, por ora — não há tela para isso ainda).
