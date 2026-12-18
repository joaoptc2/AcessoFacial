import { useEffect, useState } from "react";
import { Link, useParams } from "react-router-dom";
import {
  api,
  ApiError,
  authHeaders,
  type AccessLogItem,
  type AlarmSettings,
  type ControllerDetailDto,
  type ControllerNetworkInfo,
  type EventPhotoListItem,
  type KioskSettings,
  type PersonnelAudit,
} from "../lib/api";
import { refreshControllerStatus, useControllerStatus } from "../lib/controllerStatusStore";
import { PhoneHomeCard } from "../components/controllers/PhoneHomeCard";
import { useFeedback } from "../lib/feedback";

const TABS = ["Rede", "Relógio", "Alarmes", "Ajustes Locais", "Auditoria", "Fotos de Evento", "Log de Acessos", "Manutenção"] as const;
type Tab = (typeof TABS)[number];

export function ControllerDetailPage() {
  const { confirm, toastSuccess, toastError } = useFeedback();
  const { id } = useParams<{ id: string }>();
  const [controller, setController] = useState<ControllerDetailDto | null>(null);
  const [maintenanceNote, setMaintenanceNote] = useState("");
  // Estado vivo (polling compartilhado do painel): mostra se a porta em manutenção voltou a
  // responder à rede — o sinal para conferir com "Testar conexão" e tirá-la da manutenção.
  const { dashboard } = useControllerStatus();
  const live = dashboard?.controllers.find((c) => c.id === id) ?? null;
  const [activeTab, setActiveTab] = useState<Tab>("Rede");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const [network, setNetwork] = useState<ControllerNetworkInfo | null>(null);
  const [clock, setClock] = useState<string | null>(null);
  const [alarmSettings, setAlarmSettings] = useState<AlarmSettings | null>(null);
  const [kiosk, setKiosk] = useState<KioskSettings | null>(null);
  // Texto local do limiar de febre: commit só no BLUR — um input controlado reformatado a cada
  // tecla (toFixed) pula o cursor e impede a digitação; limites 30–45 °C protegem o aparelho.
  const [tempAlarmText, setTempAlarmText] = useState("");
  const [audit, setAudit] = useState<PersonnelAudit | null>(null);
  const [photos, setPhotos] = useState<EventPhotoListItem[]>([]);
  const [photoImages, setPhotoImages] = useState<Record<string, string>>({});
  const [accessLog, setAccessLog] = useState<AccessLogItem[]>([]);
  // Feedback local da aba Manutenção (fica ADJACENTE aos botões, não no topo da página).

  useEffect(() => {
    if (!id) return;
    api.getController(id).then(setController);
    selectTab("Rede");
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [id]);

  async function selectTab(tab: Tab) {
    if (!id) return;
    setActiveTab(tab);
    setError(null);

    try {
      if (tab === "Rede" && !network) setNetwork(await api.getNetwork(id));
      else if (tab === "Relógio") setClock(await api.getClock(id));
      else if (tab === "Alarmes" && !alarmSettings) setAlarmSettings(await api.getAlarmSettings(id));
      else if (tab === "Ajustes Locais" && !kiosk) {
        const k = await api.getKioskSettings(id);
        setKiosk(k);
        setTempAlarmText((k.temperatureAlarmThresholdX10 / 10).toFixed(1));
      }
      else if (tab === "Log de Acessos") {
        const page = await api.queryAccessLog({ controllerId: id, page: 1, pageSize: 50 });
        setAccessLog(page.items);
      } else if (tab === "Fotos de Evento") {
        const list = await api.getEventPhotos(id);
        setPhotos(list);
        await loadPhotoImages(list);
      }
    } catch (err) {
      setError(err instanceof ApiError ? err.message : "Falha ao carregar.");
    }
  }

  async function loadPhotoImages(list: EventPhotoListItem[]) {
    const updates: Record<string, string> = {};
    for (const p of list) {
      if (photoImages[p.id]) continue;
      try {
        const response = await fetch(api.eventPhotoImageUrl(p.id), { headers: authHeaders() });
        if (!response.ok) continue;
        const blob = await response.blob();
        updates[p.id] = URL.createObjectURL(blob);
      } catch {
        // ignore
      }
    }
    if (Object.keys(updates).length > 0) setPhotoImages((prev) => ({ ...prev, ...updates }));
  }

  // Mesmas regras do backend/demo oficial: valor errado torna o aparelho INALCANÇÁVEL.
  function validateNetworkForm(n: ControllerNetworkInfo): string | null {
    const mac = /^([A-Fa-f0-9]{2}-){5}[A-Fa-f0-9]{2}$/;
    const ipv4 = /^(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(\.(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3}$/;
    if (!mac.test(n.mac)) return "MAC inválido — use o formato AA-BB-CC-DD-EE-FF.";
    if (!ipv4.test(n.ip)) return "IP inválido — informe um endereço IPv4 (ex.: 192.168.19.21).";
    if (n.ip === "0.0.0.0") return "IP 0.0.0.0 não é permitido: o aparelho interpretaria como reset para 192.168.1.150.";
    if (!ipv4.test(n.ipMask)) return "Máscara inválida (ex.: 255.255.255.0).";
    if (!ipv4.test(n.ipGateway)) return "Gateway inválido — informe um endereço IPv4.";
    if (n.dns && !ipv4.test(n.dns)) return "DNS inválido — informe um IPv4 ou deixe em branco.";
    if (n.dnsBackup && !ipv4.test(n.dnsBackup)) return "DNS secundário inválido — informe um IPv4 ou deixe em branco.";
    return null;
  }

  async function writeNetwork(info: ControllerNetworkInfo, confirmMessage: string) {
    if (!id) return;
    const validationError = validateNetworkForm(info);
    if (validationError) {
      setError(validationError);
      return;
    }
    if (!(await confirm({
      title: "Gravar a configuração de rede neste controlador?",
      text: confirmMessage,
      confirmLabel: "Gravar rede",
      danger: true,
    })))
      return;
    setBusy(true);
    setError(null);
    try {
      await api.updateNetwork(id, info);
      setNetwork(info);
      toastSuccess(
        controller && info.ip !== controller.ipAddress
          ? `Configuração gravada no aparelho — o cadastro acompanhou o IP novo (${info.ip}).`
          : "Configuração de rede gravada no aparelho.",
      );
      setController(await api.getController(id));
    } catch (err) {
      setError(err instanceof ApiError ? err.message : "Falha ao salvar.");
    } finally {
      setBusy(false);
    }
  }

  async function saveNetwork() {
    if (!network) return;
    await writeNetwork(network, "Gravar esta configuração de rede no aparelho? Valores errados o tornam inalcançável até acesso físico.");
  }

  // Um clique para o que antes era painel a painel: mantém IP/MAC atuais e desliga o DHCP.
  async function fixCurrentIp() {
    if (!network) return;
    await writeNetwork(
      { ...network, autoIp: false },
      `Fixar o IP atual (${network.ip}) neste aparelho, desligando o DHCP? Com o MAC aleatório dos 8190H, esta é a forma de o IP parar de mudar a cada reinício.`,
    );
  }

  async function syncClock() {
    if (!id) return;
    setBusy(true);
    setError(null);
    try {
      await api.syncClock(id);
      setClock(await api.getClock(id));
      setController(await api.getController(id));
    } catch (err) {
      setError(err instanceof ApiError ? err.message : "Falha ao sincronizar.");
    } finally {
      setBusy(false);
    }
  }

  async function saveAlarmSettings() {
    if (!id || !alarmSettings) return;
    setBusy(true);
    setError(null);
    try {
      await api.updateAlarmSettings(id, alarmSettings);
    } catch (err) {
      setError(err instanceof ApiError ? err.message : "Falha ao salvar.");
    } finally {
      setBusy(false);
    }
  }

  async function clearAlarm() {
    if (!id) return;
    setBusy(true);
    setError(null);
    try {
      await api.clearAlarm(id);
    } catch (err) {
      setError(err instanceof ApiError ? err.message : "Falha ao silenciar.");
    } finally {
      setBusy(false);
    }
  }

  async function saveKiosk() {
    if (!id || !kiosk) return;
    setBusy(true);
    setError(null);
    try {
      await api.updateKioskSettings(id, kiosk);
    } catch (err) {
      setError(err instanceof ApiError ? err.message : "Falha ao salvar.");
    } finally {
      setBusy(false);
    }
  }

  async function runAudit() {
    if (!id) return;
    setBusy(true);
    setError(null);
    try {
      setAudit(await api.getPersonnelAudit(id));
    } catch (err) {
      setError(err instanceof ApiError ? err.message : "Falha ao comparar.");
    } finally {
      setBusy(false);
    }
  }

  async function repairAudit() {
    if (!id || !audit) return;
    if (!(await confirm({
      title: `Reenviar ${audit.missingOnDevice.length} usuário(s) a este controlador?`,
      text: "Eles constam como sincronizados no sistema mas não estão no aparelho.",
      confirmLabel: "Reenviar",
    })))
      return;
    setBusy(true);
    setError(null);
    try {
      const result = await api.repairPersonnelAudit(id);
      toastSuccess(`${result.repaired} usuário(s) marcados para re-envio (${result.enqueued} na fila). Compare de novo em alguns minutos.`);
      setAudit(await api.getPersonnelAudit(id));
    } catch (err) {
      setError(err instanceof ApiError ? err.message : "Falha ao reparar divergências.");
    } finally {
      setBusy(false);
    }
  }

  async function downloadPhotos() {
    if (!id) return;
    setBusy(true);
    setError(null);
    try {
      await api.downloadEventPhotos(id, 20);
      const list = await api.getEventPhotos(id);
      setPhotos(list);
      await loadPhotoImages(list);
    } catch (err) {
      setError(err instanceof ApiError ? err.message : "Falha ao baixar fotos.");
    } finally {
      setBusy(false);
    }
  }

  async function resyncMissingUser(userId: string, name: string) {
    if (!id) return;
    setBusy(true);
    setError(null);
    try {
      await api.repairPersonnelAuditUser(id, userId);
      toastSuccess(`Reenvio de "${name}" enfileirado. Compare de novo em alguns minutos.`);
    } catch (err) {
      setError(err instanceof ApiError ? err.message : "Falha ao reenviar o usuário.");
    } finally {
      setBusy(false);
    }
  }

  async function deleteExtraFromDevice(code: number) {
    if (!id) return;
    if (!(await confirm({
      title: `Excluir o usuário ${code} deste controlador?`,
      text: "Remove a pessoa direto do aparelho. O cadastro no sistema não é alterado.",
      confirmLabel: "Excluir do aparelho",
      danger: true,
    })))
      return;
    setBusy(true);
    setError(null);
    try {
      await api.deletePersonFromDevice(id, code);
      toastSuccess(`Usuário ${code} excluído do dispositivo.`);
      setAudit(await api.getPersonnelAudit(id));
    } catch (err) {
      setError(err instanceof ApiError ? err.message : "Falha ao excluir.");
    } finally {
      setBusy(false);
    }
  }

  async function triggerFire() {
    if (!id) return;
    if (!(await confirm({
      title: "Disparar o alarme de incêndio neste controlador?",
      text: "O alarme sonoro é acionado. As portas não são abertas.",
      confirmLabel: "Disparar alarme",
      danger: true,
    })))
      return;
    setBusy(true);
    try {
      await api.triggerFireAlarm(id);
      toastSuccess("Alarme de incêndio disparado no controlador.");
    } catch (err) {
      toastError(`Falha ao disparar o alarme: ${err instanceof ApiError ? err.message : "erro inesperado"}`);
    } finally {
      setBusy(false);
    }
  }

  async function enterMaintenance() {
    if (!id) return;
    if (!(await confirm({
      title: "Colocar esta porta em manutenção?",
      text:
        "O sistema para de mandar trabalho automático a ela: cadastros, remoções, monitoramento e coleta de registros " +
        "ficam em espera, sem tocar o aparelho, até você tirá-la da manutenção. Remoção em espera significa que uma " +
        "credencial revogada pode continuar no aparelho até ele voltar.",
      confirmLabel: "Colocar em manutenção",
    })))
      return;
    setBusy(true);
    try {
      await api.setMaintenance(id, { enabled: true, note: maintenanceNote.trim() || undefined });
      setController(await api.getController(id));
      void refreshControllerStatus();
      toastSuccess("Porta em manutenção. O tráfego automático para ela está pausado.");
    } catch (err) {
      toastError(`Falha ao colocar em manutenção: ${err instanceof ApiError ? err.message : "erro inesperado"}`);
    } finally {
      setBusy(false);
    }
  }

  async function leaveMaintenance() {
    if (!id) return;
    setBusy(true);
    try {
      const r = await api.setMaintenance(id, { enabled: false });
      setController(await api.getController(id));
      setMaintenanceNote("");
      void refreshControllerStatus();
      const grades =
        r.timeGroupsPushed === false
          ? " A porta ainda não respondeu: as grades de horário não chegaram — reaplique-as quando ela voltar."
          : "";
      toastSuccess(
        `Porta de volta à operação: ${r.requeued} usuário(s) devolvido(s) à fila.${grades} ` +
          "Rode a Auditoria para conferir se alguém excluído do sistema durante a manutenção ficou no aparelho.",
      );
    } catch (err) {
      toastError(`Falha ao tirar da manutenção: ${err instanceof ApiError ? err.message : "erro inesperado"}`);
    } finally {
      setBusy(false);
    }
  }

  async function resyncAll() {
    if (!id) return;
    if (!(await confirm({
      title: "Resincronizar este controlador do zero?",
      text: "Apaga TODAS as pessoas do aparelho e reenvia os cadastros do sistema. Durante o processo o controlador fica sem cadastro nenhum.",
      confirmLabel: "Apagar e reenviar",
      danger: true,
    })))
      return;
    setBusy(true);
    try {
      const r = await api.resyncAllController(id);
      toastSuccess(r.message ?? "Resincronização iniciada em segundo plano.");
    } catch (err) {
      toastError(`Falha ao resincronizar: ${err instanceof ApiError ? err.message : "erro inesperado"}`);
    } finally {
      setBusy(false);
    }
  }

  async function reboot() {
    if (!id) return;
    if (!(await confirm({
      title: "Reiniciar este controlador agora?",
      text: "O aparelho fica fora do ar por alguns instantes (boot físico). Portas e reconhecimento facial não funcionam até ele voltar.",
      confirmLabel: "Reiniciar",
      danger: true,
    })))
      return;
    setBusy(true);
    try {
      await api.rebootController(id);
      toastSuccess("Comando de reinício enviado ao controlador.");
    } catch (err) {
      toastError(`Falha ao reiniciar: ${err instanceof ApiError ? err.message : "erro inesperado"}`);
    } finally {
      setBusy(false);
    }
  }

  if (!controller) return <p className="text-muted">Carregando...</p>;

  return (
    <div>
      <h2>{controller.name}</h2>
      <p className="text-muted">
        {controller.ipAddress}:{controller.port} — SN <code>{controller.serialNumber}</code>
      </p>
      <Link to="/controllers" className="btn btn-outline btn-sm" style={{ marginBottom: "1rem", display: "inline-block" }}>
        ← Voltar para controladores
      </Link>

      {controller.maintenanceSinceUtc && (
        <div className="alert alert-warning">
          <strong>Porta em manutenção</strong> desde {new Date(controller.maintenanceSinceUtc).toLocaleString()}
          {controller.maintenanceNote && <> — {controller.maintenanceNote}</>}. Cadastros, remoções, monitoramento e
          coleta estão em espera.{" "}
          {live?.online && <strong>Ela voltou a responder à rede: confira com "Testar conexão" e tire-a da manutenção. </strong>}
          <button className="btn btn-outline btn-sm" onClick={() => selectTab("Manutenção")}>
            Gerenciar
          </button>
        </div>
      )}

      <div className="btn-group" style={{ borderBottom: "1px solid var(--border-color)", marginBottom: "1rem", paddingBottom: "0.5rem" }}>
        {TABS.map((tab) => (
          <button
            key={tab}
            className="btn btn-sm"
            style={
              activeTab === tab
                ? { background: "var(--brand)", color: "#fff" }
                : { background: "transparent", border: "1px solid transparent", color: "var(--text-muted)" }
            }
            onClick={() => selectTab(tab)}
          >
            {tab}
          </button>
        ))}
      </div>

      {error && <div className="alert alert-danger">{error}</div>}

      {activeTab === "Rede" &&
        (network === null ? (
          <p className="text-muted">Carregando configuração de rede...</p>
        ) : (
          <div className="card" style={{ maxWidth: 640 }}>
            <div className="form-row" style={{ marginBottom: "0.75rem" }}>
              <div className="form-field">
                <label>IP</label>
                <input value={network.ip} onChange={(e) => setNetwork({ ...network, ip: e.target.value })} />
              </div>
              <div className="form-field">
                <label>Máscara</label>
                <input value={network.ipMask} onChange={(e) => setNetwork({ ...network, ipMask: e.target.value })} />
              </div>
              <div className="form-field">
                <label>Gateway</label>
                <input value={network.ipGateway} onChange={(e) => setNetwork({ ...network, ipGateway: e.target.value })} />
              </div>
              <div className="form-field">
                <label>MAC</label>
                <input value={network.mac} onChange={(e) => setNetwork({ ...network, mac: e.target.value })} />
              </div>
              <div className="form-field">
                <label>DNS</label>
                <input value={network.dns} onChange={(e) => setNetwork({ ...network, dns: e.target.value })} />
              </div>
              <div className="form-field">
                <label>DNS secundário</label>
                <input value={network.dnsBackup} onChange={(e) => setNetwork({ ...network, dnsBackup: e.target.value })} />
              </div>
              <div className="form-field">
                <label>Porta UDP</label>
                <input type="number" value={network.udpPort} onChange={(e) => setNetwork({ ...network, udpPort: Number(e.target.value) })} />
              </div>
              <div className="form-field">
                <label>IP do servidor (phone-home)</label>
                <input value={network.serverIp} onChange={(e) => setNetwork({ ...network, serverIp: e.target.value })} />
              </div>
              <div className="form-field">
                <label>Porta do servidor</label>
                <input
                  type="number"
                  value={network.serverPort}
                  onChange={(e) => setNetwork({ ...network, serverPort: Number(e.target.value) })}
                />
              </div>
              <div className="form-field" style={{ flexDirection: "row", alignItems: "center", gap: "0.4rem" }}>
                <input type="checkbox" id="autoIp" checked={network.autoIp} onChange={(e) => setNetwork({ ...network, autoIp: e.target.checked })} />
                <label htmlFor="autoIp" style={{ margin: 0 }}>
                  Obter IP automaticamente (DHCP)
                </label>
              </div>
            </div>
            <div className="alert" style={{ background: "#fffbeb", border: "1px solid #fde68a", color: "#92400e" }}>
              Cuidado: um IP incorreto torna o controlador inacessível pela rede até acesso físico. MAC no formato
              AA-BB-CC-DD-EE-FF. Nos 8190H o MAC é <strong>aleatório a cada reinício</strong> — reserva DHCP por MAC não
              funciona; com DHCP desligado (IP estático) o problema some.
            </div>
            <div className="btn-group">
              <button className="btn btn-primary" onClick={saveNetwork} disabled={busy}>
                Salvar configuração de rede
              </button>
              {network.autoIp && (
                <button
                  className="btn btn-outline"
                  onClick={fixCurrentIp}
                  disabled={busy}
                  title="Mantém o IP e o MAC atuais e desliga o DHCP — o IP para de mudar a cada reinício."
                >
                  Fixar IP atual (desligar DHCP)
                </button>
              )}
            </div>
          </div>
        ))}

      {activeTab === "Rede" && id && (
        <PhoneHomeCard
          controllerId={id}
          onChanged={async () => {
            // Ativar grava IP/porta do servidor no aparelho e pode trocar o IP do cadastro.
            setController(await api.getController(id));
            try {
              setNetwork(await api.getNetwork(id));
            } catch {
              // a leitura da rede é só para atualizar o formulário
            }
          }}
        />
      )}

      {activeTab === "Relógio" && (
        <div className="card" style={{ maxWidth: 480 }}>
          <p>
            Horário do controlador: <strong>{clock ? new Date(clock).toLocaleString() : "—"}</strong>
          </p>
          <p>
            Horário deste servidor: <strong>{new Date().toLocaleString()}</strong>
          </p>
          <p className="text-muted">
            Última sincronização registrada: {controller.lastClockSyncAtUtc ? new Date(controller.lastClockSyncAtUtc).toLocaleString() : "nunca"}
          </p>
          <button className="btn btn-primary" onClick={syncClock} disabled={busy}>
            Sincronizar com o horário deste servidor
          </button>
        </div>
      )}

      {activeTab === "Alarmes" &&
        (alarmSettings === null ? (
          <p className="text-muted">Carregando configuração de alarmes...</p>
        ) : (
          <div className="card" style={{ maxWidth: 640 }}>
            <div className="form-row" style={{ marginBottom: "0.75rem" }}>
              <label style={{ display: "flex", alignItems: "center", gap: "0.4rem", fontWeight: 400 }}>
                <input
                  type="checkbox"
                  checked={alarmSettings.fireAlarmEnabled}
                  onChange={(e) => setAlarmSettings({ ...alarmSettings, fireAlarmEnabled: e.target.checked })}
                />
                Alarme de incêndio
              </label>
              <label style={{ display: "flex", alignItems: "center", gap: "0.4rem", fontWeight: 400 }}>
                <input
                  type="checkbox"
                  checked={alarmSettings.blacklistAlarmEnabled}
                  onChange={(e) => setAlarmSettings({ ...alarmSettings, blacklistAlarmEnabled: e.target.checked })}
                />
                Alarme de lista negra
              </label>
              <label style={{ display: "flex", alignItems: "center", gap: "0.4rem", fontWeight: 400 }}>
                <input
                  type="checkbox"
                  checked={alarmSettings.tamperAlarmEnabled}
                  onChange={(e) => setAlarmSettings({ ...alarmSettings, tamperAlarmEnabled: e.target.checked })}
                />
                Alarme de sabotagem (tamper)
              </label>
              <label style={{ display: "flex", alignItems: "center", gap: "0.4rem", fontWeight: 400 }}>
                <input
                  type="checkbox"
                  checked={alarmSettings.legalVerificationCloseAlarmEnabled}
                  onChange={(e) => setAlarmSettings({ ...alarmSettings, legalVerificationCloseAlarmEnabled: e.target.checked })}
                />
                Alarme em abertura por credencial válida
              </label>
              <label style={{ display: "flex", alignItems: "center", gap: "0.4rem", fontWeight: 400 }}>
                <input
                  type="checkbox"
                  checked={alarmSettings.illegalVerificationAlarmEnabled}
                  onChange={(e) => setAlarmSettings({ ...alarmSettings, illegalVerificationAlarmEnabled: e.target.checked })}
                />
                Alarme de credencial inválida
              </label>
              <div className="form-field" style={{ minWidth: 90 }}>
                <label>Tentativas</label>
                <input
                  type="number"
                  value={alarmSettings.illegalVerificationTimes}
                  onChange={(e) => setAlarmSettings({ ...alarmSettings, illegalVerificationTimes: Number(e.target.value) })}
                />
              </div>
              <label style={{ display: "flex", alignItems: "center", gap: "0.4rem", fontWeight: 400 }}>
                <input
                  type="checkbox"
                  checked={alarmSettings.duressAlarmEnabled}
                  onChange={(e) => setAlarmSettings({ ...alarmSettings, duressAlarmEnabled: e.target.checked })}
                />
                Alarme de coação (senha de pânico)
              </label>
              <div className="form-field">
                <label>Senha</label>
                <input
                  value={alarmSettings.duressPassword ?? ""}
                  onChange={(e) => setAlarmSettings({ ...alarmSettings, duressPassword: e.target.value })}
                />
              </div>
              <label style={{ display: "flex", alignItems: "center", gap: "0.4rem", fontWeight: 400 }}>
                <input
                  type="checkbox"
                  checked={alarmSettings.openDoorTimeoutAlarmEnabled}
                  onChange={(e) => setAlarmSettings({ ...alarmSettings, openDoorTimeoutAlarmEnabled: e.target.checked })}
                />
                Porta aberta além do tempo
              </label>
              <div className="form-field" style={{ minWidth: 90 }}>
                <label>Segundos</label>
                <input
                  type="number"
                  value={alarmSettings.openDoorTimeoutSeconds}
                  onChange={(e) => setAlarmSettings({ ...alarmSettings, openDoorTimeoutSeconds: Number(e.target.value) })}
                />
              </div>
            </div>
            <div className="btn-group">
              <button className="btn btn-primary" onClick={saveAlarmSettings} disabled={busy}>
                Salvar configuração de alarmes
              </button>
              <button className="btn btn-danger-outline" onClick={clearAlarm} disabled={busy}>
                Silenciar alarmes ativos
              </button>
              <Link to="/alarmevents" className="btn btn-outline">
                Ver log de alarmes
              </Link>
            </div>
          </div>
        ))}

      {activeTab === "Ajustes Locais" &&
        (kiosk === null ? (
          <p className="text-muted">Carregando ajustes locais...</p>
        ) : (
          <div className="card" style={{ maxWidth: 720 }}>
            {/* Valores/rotulagem conforme o protocolo oficial do 8190H (Classe I, comandos
                0x21-0x29): nada de números crus para quem opera a tela. */}
            <div className="form-row" style={{ marginBottom: "0.75rem" }}>
              <div className="form-field" style={{ minWidth: 170 }}>
                <label>Idioma do aparelho</label>
                <select value={kiosk.language} onChange={(e) => setKiosk({ ...kiosk, language: Number(e.target.value) })}>
                  <option value={6}>Português (Brasil)</option>
                  <option value={13}>Português (Portugal)</option>
                  <option value={2}>Inglês</option>
                  <option value={7}>Espanhol</option>
                  <option value={1}>Chinês</option>
                  {![6, 13, 2, 7, 1].includes(kiosk.language) && (
                    <option value={kiosk.language}>Outro (código {kiosk.language})</option>
                  )}
                </select>
              </div>
              <div className="form-field" style={{ minWidth: 160 }}>
                <label>Volume ({kiosk.volume === 0 ? "mudo" : kiosk.volume}/10)</label>
                <input
                  type="range"
                  min={0}
                  max={10}
                  value={kiosk.volume}
                  onChange={(e) => setKiosk({ ...kiosk, volume: Number(e.target.value) })}
                />
              </div>
              <div className="form-field" style={{ minWidth: 200 }}>
                <label>Luz de preenchimento</label>
                <select value={kiosk.fillLightMode} onChange={(e) => setKiosk({ ...kiosk, fillLightMode: Number(e.target.value) })}>
                  <option value={0}>Sempre desligada</option>
                  <option value={1}>Sempre ligada</option>
                  <option value={2}>Acende ao detectar pessoa</option>
                </select>
              </div>
              <div className="form-field" style={{ minWidth: 170 }}>
                <label>Detecção de máscara</label>
                <select value={kiosk.maskDetectionMode} onChange={(e) => setKiosk({ ...kiosk, maskDetectionMode: Number(e.target.value) })}>
                  <option value={0}>Desligada</option>
                  <option value={1}>Ligada</option>
                </select>
              </div>
              <div className="form-field" style={{ minWidth: 200 }}>
                <label>Distância de reconhecimento</label>
                <select value={kiosk.faceIdentifyRange} onChange={(e) => setKiosk({ ...kiosk, faceIdentifyRange: Number(e.target.value) })}>
                  <option value={1}>Curta (0,2–0,5 m)</option>
                  <option value={2}>Média (0,2–1,5 m)</option>
                  <option value={3}>Longa (acima de 1,5 m)</option>
                  {![1, 2, 3].includes(kiosk.faceIdentifyRange) && (
                    <option value={kiosk.faceIdentifyRange}>Outro (código {kiosk.faceIdentifyRange})</option>
                  )}
                </select>
              </div>
              <div className="form-field" style={{ minWidth: 200 }}>
                <label>Detecção de vida (anti-foto)</label>
                <select value={kiosk.livenessDetectionMode} onChange={(e) => setKiosk({ ...kiosk, livenessDetectionMode: Number(e.target.value) })}>
                  <option value={0}>Desligada</option>
                  <option value={1}>Ligada</option>
                </select>
              </div>
              <div className="form-field" style={{ minWidth: 170 }}>
                <label>Rigor da detecção de vida (1–99)</label>
                <input
                  type="number"
                  min={1}
                  max={99}
                  value={kiosk.livenessSimilarity}
                  onChange={(e) =>
                    setKiosk({ ...kiosk, livenessSimilarity: Math.min(99, Math.max(1, Number(e.target.value) || 1)) })
                  }
                />
              </div>
              <div className="form-field" style={{ minWidth: 190 }}>
                <label>Medição de temperatura</label>
                <select
                  value={kiosk.temperatureDetectionMode}
                  onChange={(e) => setKiosk({ ...kiosk, temperatureDetectionMode: Number(e.target.value) })}
                >
                  <option value={0}>Desligada</option>
                  <option value={1}>Ligada</option>
                </select>
              </div>
              <div className="form-field" style={{ minWidth: 190 }}>
                <label>Mostrar temperatura na tela</label>
                <select
                  value={kiosk.temperatureDisplayMode}
                  onChange={(e) => setKiosk({ ...kiosk, temperatureDisplayMode: Number(e.target.value) })}
                >
                  <option value={0}>Não mostrar</option>
                  <option value={1}>Mostrar</option>
                </select>
              </div>
              <div className="form-field" style={{ minWidth: 190 }}>
                <label>Alarme de febre acima de (°C)</label>
                <input
                  type="number"
                  step="0.1"
                  min={30}
                  max={45}
                  value={tempAlarmText}
                  onChange={(e) => setTempAlarmText(e.target.value)}
                  onBlur={() => {
                    const parsed = Number(tempAlarmText.replace(",", "."));
                    const clamped = Number.isFinite(parsed) && parsed > 0
                      ? Math.min(45, Math.max(30, parsed))
                      : kiosk.temperatureAlarmThresholdX10 / 10;
                    setKiosk({ ...kiosk, temperatureAlarmThresholdX10: Math.round(clamped * 10) });
                    setTempAlarmText(clamped.toFixed(1));
                  }}
                />
              </div>
            </div>
            <button className="btn btn-primary" onClick={saveKiosk} disabled={busy}>
              Salvar ajustes locais
            </button>
          </div>
        ))}

      {activeTab === "Auditoria" && (
        <div>
          <p className="text-muted">Compara os usuários efetivamente cadastrados no controlador com as permissões no nosso banco.</p>
          <button className="btn btn-primary" style={{ marginBottom: "1rem" }} onClick={runAudit} disabled={busy}>
            Comparar agora
          </button>
          {audit && (
            <>
              <p>
                No dispositivo: <strong>{audit.deviceCount}</strong> — Esperado no banco: <strong>{audit.expectedCount}</strong>
              </p>
              <div style={{ display: "flex", gap: "2rem" }}>
                <div>
                  <h4 style={{ fontSize: "0.85rem", textTransform: "uppercase", color: "var(--text-muted)" }}>Faltando no dispositivo</h4>
                  {audit.missingOnDevice.length === 0 ? (
                    <p className="text-muted">Nenhum.</p>
                  ) : (
                    <>
                      <ul style={{ listStyle: "none", paddingLeft: 0 }}>
                        {audit.missingOnDevice.map((u) => (
                          <li key={u.userId} style={{ display: "flex", alignItems: "center", gap: "0.5rem", marginBottom: "0.3rem" }}>
                            <span>
                              {u.name} <span className="text-muted">#{u.userCode}</span>
                              {u.type === "Visitor" && <span className="pill" style={{ marginLeft: "0.4rem" }}>Visitante</span>}
                            </span>
                            <button className="btn btn-outline btn-sm" disabled={busy} onClick={() => resyncMissingUser(u.userId, u.name)}>
                              Resincronizar
                            </button>
                          </li>
                        ))}
                      </ul>
                      <button className="btn btn-primary btn-sm" disabled={busy} onClick={repairAudit}>
                        Reparar divergências (re-enviar todos os faltantes)
                      </button>
                    </>
                  )}
                </div>
                <div>
                  <h4 style={{ fontSize: "0.85rem", textTransform: "uppercase", color: "var(--text-muted)" }}>Extra no dispositivo (não esperado)</h4>
                  {audit.extraOnDevice.length === 0 ? (
                    <p className="text-muted">Nenhum.</p>
                  ) : (
                    <ul style={{ listStyle: "none", paddingLeft: 0 }}>
                      {audit.extraOnDevice.map((code) => (
                        <li key={code} style={{ display: "flex", alignItems: "center", gap: "0.5rem", marginBottom: "0.3rem" }}>
                          <span>{code}</span>
                          <button className="btn btn-danger-outline btn-sm" disabled={busy} onClick={() => deleteExtraFromDevice(code)}>
                            Excluir do dispositivo
                          </button>
                        </li>
                      ))}
                    </ul>
                  )}
                </div>
              </div>
            </>
          )}
        </div>
      )}

      {activeTab === "Fotos de Evento" && (
        <div>
          <p className="text-muted">Baixa as fotos capturadas pelo controlador nos eventos de acesso mais recentes.</p>
          <button className="btn btn-primary" style={{ marginBottom: "1rem" }} onClick={downloadPhotos} disabled={busy}>
            Baixar fotos recentes
          </button>
          {photos.length === 0 ? (
            <p className="text-muted">Nenhuma foto baixada ainda.</p>
          ) : (
            <div style={{ display: "grid", gridTemplateColumns: "repeat(auto-fill, minmax(160px, 1fr))", gap: "0.75rem" }}>
              {photos.map((p) => (
                <div className="card" key={p.id} style={{ padding: "0.5rem" }}>
                  {photoImages[p.id] && (
                    <img src={photoImages[p.id]} alt="Foto do evento" style={{ width: "100%", borderRadius: "0.3rem" }} />
                  )}
                  <p style={{ fontSize: "0.8rem", margin: "0.4rem 0 0" }}>Usuário: {p.userCode ?? "?"}</p>
                  <p className="text-muted" style={{ fontSize: "0.75rem", margin: 0 }}>
                    {new Date(p.capturedAtUtc).toLocaleString()}
                  </p>
                </div>
              ))}
            </div>
          )}
        </div>
      )}

      {activeTab === "Log de Acessos" && (
        <div>
          <p className="text-muted">Acessos mais recentes registrados NESTE controlador.</p>
          {accessLog.length === 0 ? (
            <p className="text-muted">Nenhum acesso registrado ainda.</p>
          ) : (
            <div className="table-wrap">
              <table>
                <thead>
                  <tr>
                    <th>Data/hora</th>
                    <th>Usuário</th>
                    <th>Código</th>
                    <th>Método</th>
                    <th>Resultado</th>
                  </tr>
                </thead>
                <tbody>
                  {accessLog.map((l) => (
                    <tr key={l.id}>
                      <td>{new Date(l.timestampUtc).toLocaleString()}</td>
                      <td>{l.userName ?? "—"}</td>
                      <td>{l.userCode ?? "—"}</td>
                      <td>{l.method}</td>
                      <td>
                        <span className={l.granted ? "pill pill-success" : "pill pill-danger"}>
                          {l.granted ? "Concedido" : "Negado"}
                        </span>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
          <Link to={`/accesslog`} className="btn btn-outline btn-sm" style={{ marginTop: "0.75rem", display: "inline-block" }}>
            Ver log completo (com filtros)
          </Link>
        </div>
      )}

      {activeTab === "Manutenção" && (
        <div className="card" style={{ maxWidth: 640 }}>
          <h4 style={{ marginTop: 0 }}>Modo manutenção</h4>
          {controller.maintenanceSinceUtc ? (
            <>
              <p style={{ marginTop: 0 }}>
                Em manutenção desde <strong>{new Date(controller.maintenanceSinceUtc).toLocaleString()}</strong>
                {controller.maintenanceNote && <> — {controller.maintenanceNote}</>}.{" "}
                {live && (live.online ? "Responde à rede agora." : "Sem resposta de rede.")}
              </p>
              <p className="text-muted">
                Ao sair, as grades de horário são reenviadas e todos os cadastros e remoções que ficaram em espera voltam
                para a fila na hora.
              </p>
              <button className="btn btn-primary" onClick={leaveMaintenance} disabled={busy}>
                Tirar da manutenção
              </button>
            </>
          ) : (
            <>
              <p className="text-muted" style={{ marginTop: 0 }}>
                Para uma porta sabidamente fora do ar, à espera de conserto. O sistema para de mandar trabalho automático
                a ela — monitoramento, coleta de registros, cadastros e remoções ficam em espera, sem tocar o aparelho — e
                nada se perde: ao sair, tudo volta para a fila. Os comandos manuais desta tela continuam funcionando.
              </p>
              <div className="form-field" style={{ marginBottom: "0.75rem" }}>
                <label>Motivo (opcional)</label>
                <input
                  value={maintenanceNote}
                  maxLength={200}
                  placeholder="ex.: aguardando troca da fonte"
                  onChange={(e) => setMaintenanceNote(e.target.value)}
                />
              </div>
              <button className="btn btn-primary" onClick={enterMaintenance} disabled={busy}>
                Colocar em manutenção
              </button>
            </>
          )}

          <hr className="divider" />

          <h4>Resincronização forçada</h4>
          <p className="text-muted" style={{ marginTop: 0 }}>
            Apaga <strong>todas</strong> as pessoas deste controlador e reenvia os usuários cadastrados no
            sistema com permissão nele. Útil para corrigir divergências ou faces duplicadas.
          </p>
          <button
            className="btn btn-danger-outline"
            onClick={resyncAll}
            disabled={busy || !!controller.maintenanceSinceUtc}
            title={controller.maintenanceSinceUtc ? "Tire a porta da manutenção antes: senão o aparelho ficaria vazio até ela voltar." : undefined}
          >
            Resincronizar (forçar)
          </button>

          <hr className="divider" />

          <h4>Reiniciar controlador</h4>
          <p className="text-muted" style={{ marginTop: 0 }}>
            Reinicia o aparelho remotamente. Útil para destravar um controlador travado sem precisar de
            acesso físico. Portas e reconhecimento ficam fora do ar durante o boot.
          </p>
          <button className="btn btn-danger-outline" onClick={reboot} disabled={busy}>
            Reiniciar controlador
          </button>

          <hr className="divider" />

          <h4>Alarme de incêndio</h4>
          <p className="text-muted" style={{ marginTop: 0 }}>Dispara o alarme de incêndio neste controlador.</p>
          <button className="btn btn-danger" onClick={triggerFire} disabled={busy}>
            Disparar alarme de incêndio
          </button>
        </div>
      )}
    </div>
  );
}
