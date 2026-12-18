# Piloto: aparelho chama o servidor (phone-home) em 2 portas

Objetivo: provar, em duas portas, que o modo "aparelho chama o servidor" funciona num 8190H
de verdade e permite ligar o DHCP sem perder o aparelho. Só depois disso estender às demais.
Como funciona e por quê: README, seção "Aparelho chama o servidor (phone-home TCP)".

**Portas sugeridas** (pelo log de desempenho de 11 a 18/12/2026):

| Ordem | Porta | Por quê | Linha de base (11–18/12) |
|---|---|---|---|
| 1ª | **Consultório 1** | A mais saudável. Se algo falhar, é o modo novo, não o aparelho. | 0,3% de falha, 0 h de circuito aberto, perdeu o monitoramento 1× |
| 2ª | **Quarto 5** | Intermitente: perde a conexão de monitoramento ~7×/dia. É onde se espera ganho. | 12,9% de falha, 3,0 h de circuito aberto, perdeu o monitoramento 51× |

Evite no piloto: CTI e Farmácia (críticas) e Consultório 2 (fora do ar, precisa de visita física).

---

## Passo 0 — Antes de começar

1. **Servidor atualizado** para a versão com phone-home (guia de instalação, seção 13 — inclui
   migrations novas). Confira em *Controladores → (porta) → aba Rede* se aparece o painel
   "Aparelho chama o servidor".
2. **Servidor com IP fixo** na rede dos aparelhos. Anote-o (ex.: `192.168.19.10`).
3. **DHCP da rede dos aparelhos não pode distribuir os IPs fixos** que os outros controladores
   usam hoje (192.168.19.71–.95 no cadastro atual). A Copa 13 já recebeu .236, .213 e .163 do
   DHCP, então existe um servidor DHCP nessa rede — confirme com a TI que a faixa dele não
   sobrepõe os IPs fixos. Se sobrepuser, um aparelho do piloto pode pegar o IP de outro.
4. **Alguém com acesso físico** às duas portas durante as ativações (para o caso de precisar
   reconfigurar pelo menu do aparelho).
5. **Foto da aba Rede** de cada porta do piloto (IP, máscara, gateway, porta) — para voltar atrás.
6. Na tela de cadastro (Controladores → Editar → avançado), confira que a **URL do painel web (QR)** das
   duas portas é `http://<IP do aparelho>`. É essa forma que acompanha o IP novo; uma URL
   personalizada não acompanha, e o QR de visitante pararia de funcionar com DHCP.

## Passo 1 — Ligar o servidor phone-home

Em `/etc/hospitalaccess/api.env`, acrescente:
```
PhoneHome__Enabled=true
PhoneHome__AdvertisedServerIp=192.168.19.10
PhoneHome__Port=8000
```
(`AdvertisedServerIp` = IP do servidor **na rede dos aparelhos**; é o que fica gravado neles.)

Confira que a porta está livre, libere no firewall **só para a rede dos aparelhos** e reinicie:
```bash
sudo ss -ltnp | grep ':8000 ' || echo "porta 8000 livre"
sudo ufw allow from 192.168.19.0/24 to any port 8000 proto tcp
sudo systemctl restart hospitalaccess-api
journalctl -u hospitalaccess-api -n 200 --no-pager | grep -i "phone-home"
```
Esperado: `Phone-home: servidor TCP escutando em 0.0.0.0:8000.`
Se aparecer `não foi possível abrir 0.0.0.0:8000`, a porta está ocupada: escolha outra em
`PhoneHome__Port` (e no `ufw`) e reinicie.

> ⚠️ A porta 8000 **nunca** pode ficar aberta para a rede geral do hospital: qualquer máquina
> que a alcance pode se passar por um aparelho (README, "Segurança").

De uma máquina **na rede dos aparelhos**, teste que ela chega ao servidor:
```bash
nc -vz 192.168.19.10 8000     # "succeeded"/"open"
```

Ligar o servidor **não muda nada** nas portas: todas continuam no modo atual até serem ativadas.

## Passo 2 — Ativar na 1ª porta (Consultório 1), ainda com IP fixo

*Controladores → Consultório 1 → aba Rede → painel "Aparelho chama o servidor"*

1. **Verificar no aparelho** → deve dizer "modo cliente desligado".
2. **Ativar nesta porta** → confirmar. Leva até ~40 s.
   - Sucesso: "Conectado pelo phone-home a partir de 192.168.19.74"; o painel mostra
     *Conexão do aparelho: aberta*.
   - Falha: a mensagem diz o motivo que o aparelho reportou ("falha ao conectar por TCP",
     "servidor sem resposta"…). **A porta continua no modo antigo, funcionando.** Quase sempre é
     firewall ou `AdvertisedServerIp` errado; corrija e clique em Ativar de novo.
3. Teste, nesta ordem:
   - **Abrir a porta** remotamente (Controladores → Controlar).
   - Aba **Relógio** → ler o horário do aparelho.
   - Uma pessoa passa a face → aparece em **Log de Acessos** (filtro pela porta).
   - Editar um usuário de teste com permissão nessa porta → a sincronização conclui.
4. **Deixe 24 h assim, com IP fixo.** Isso separa "o modo novo funciona" de "o DHCP funciona".
   Acompanhe o log:
   ```bash
   journalctl -u hospitalaccess-api --since "24 hours ago" --no-pager | grep -iE "phone-home" | tail -50
   ```
   Algumas reconexões por dia são normais. Muitas linhas `desconectou` / `derrubando a conexão`
   para o mesmo SN indicam conexão instável — anote e me mande.

## Passo 3 — Ligar o DHCP na 1ª porta

Só se o passo 2 passou 24 h sem problema.

1. Aba **Rede** → marque *Obter IP automaticamente (DHCP)* → **Salvar configuração de rede**.
2. O aparelho pode trocar de IP na hora ou só no próximo reinício. Para provar, reinicie-o:
   aba **Manutenção → Reiniciar controlador**.
3. Em 1–2 minutos ele deve voltar: painel phone-home com *aberta*, possivelmente com IP novo.
   Se o IP mudou, a aba **Auditoria** registra `IpPhoneHome <antigo>→<novo>` e o log diz
   `o IP de Consultório 1 … mudou`. Logo após o reinício pode aparecer uma linha `RECUSADA`
   para o próprio SN: é a trava de segurança esperando a conexão antiga silenciar (até 60 s).
4. Repita os testes do passo 2.3 e gere um **QR de visitante** para essa porta (usa o painel
   HTTP do aparelho, que agora acompanha o IP).

## Passo 4 — 2ª porta (Quarto 5)

Repita os passos 2 e 3 no Quarto 5 (24 h com IP fixo, depois DHCP).

## Passo 5 — Medir se melhorou (1 semana depois)

1. Exporte o CSV de desempenho (tela **Logs (Dev)** → Diagnóstico de desempenho) cobrindo ~7 dias **depois**
   da ativação.
2. Compare com a linha de base da tabela do topo, por porta: % de falha nas tentativas, horas
   com circuito aberto e quantas vezes perdeu o monitoramento.
3. Se quiser, me mande o CSV: faço a mesma análise do log de 11–18/12.

**Critério de sucesso:** o Quarto 5 cai visivelmente em falhas/perdas de monitoramento e o
Consultório 1 não piora; troca de IP por DHCP é absorvida sozinha. **Critério de parada:** porta
offline > 10 min sem explicação, comandos falhando mais do que antes, ou conflito de IP.

---

## Como voltar atrás

**Com o aparelho conectado** (a ordem importa):
1. Aba Rede → **Fixar IP atual (desligar DHCP)**. Com o phone-home ainda ativo, essa gravação
   chega ao aparelho pela conexão dele.
2. Painel phone-home → **Desativar**. O modo cliente do aparelho é desligado e o servidor volta a
   discar para o IP do cadastro.

Se desativar antes de fixar o IP, o servidor passa a discar para um IP que o DHCP pode trocar
no próximo reinício.

**Com o aparelho fora do ar:** Desativar → "Trocar só o cadastro"; depois, no próprio aparelho
(menu local), volte o IP para o fixo anotado no passo 0 e desligue o modo cliente.

**Desligar o servidor phone-home inteiro** (`PhoneHome__Enabled=false`): primeiro **desative
todas as portas** que estiverem nesse modo — senão elas ficam sem comunicação nenhuma.

## Problemas comuns

| Sintoma | Causa provável | O que fazer |
|---|---|---|
| Painel: "servidor phone-home está desligado" | Variável não aplicada | Conferir `api.env` e reiniciar o serviço |
| Painel: "não conseguiu abrir a porta" | Porta ocupada | Outra `PhoneHome__Port` + `ufw` + reiniciar |
| Ativar: "não conectou em 30 s" | Firewall, `AdvertisedServerIp` errado, rota | `nc -vz` a partir da rede dos aparelhos; corrigir; Ativar de novo |
| Porta offline: "Aparelho não está conectado ao servidor (modo phone-home)" | Aparelho desligado / sem rede | Visita física. O reboot remoto não chega a um aparelho sem conexão |
| Log `RECUSADA` repetido para o mesmo SN, fora de um reinício | Algo na rede dos aparelhos usando o SN | Investigar o IP citado no log com a TI |
| Log `… não está cadastrado` | Aparelho com modo cliente apontando para cá, mas fora do cadastro | Cadastrar ou desligar o modo cliente nele |
| QR de visitante falha depois do DHCP | URL do painel personalizada (não acompanha o IP) | Ajustar para `http://<IP>` no cadastro |
