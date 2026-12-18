import { useCallback, useEffect, useState } from "react";
import { api, ApiError, type PhoneHomeState } from "../../lib/api";
import { useFeedback } from "../../lib/feedback";

interface Props {
  controllerId: string;
  /** Chamado depois de ativar/desativar — o cadastro (modo e IP) mudou. */
  onChanged: () => void;
}

const CLIENT_MODE: Record<number, string> = { 0: "desligado", 1: "UDP", 2: "TCP Client", 3: "TCP Client + TLS", 4: "MQTT", 5: "MQTT + TLS" };
const CONNECT_STATUS: Record<number, string> = { 0: "não conectado", 1: "conectado", 2: "UDP (sem estado)", 255: "modo cliente desligado" };

function when(iso: string | null | undefined) {
  return iso ? new Date(iso).toLocaleString() : "—";
}

/**
 * Modo "aparelho chama o servidor" desta porta. A ativação configura o aparelho pelo canal
 * que já funciona e só troca o modo no cadastro depois que a conexão dele chega ao servidor.
 */
export function PhoneHomeCard({ controllerId, onChanged }: Props) {
  const { confirm, toastSuccess, toastError } = useFeedback();
  const [state, setState] = useState<PhoneHomeState | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const load = useCallback(
    async (device = false) => {
      setError(null);
      try {
        setState(await api.getPhoneHome(controllerId, device));
      } catch (err) {
        setError(err instanceof ApiError ? err.message : "Falha ao carregar o estado do phone-home.");
      }
    },
    [controllerId],
  );

  useEffect(() => {
    load();
  }, [load]);

  async function run(action: () => Promise<void>) {
    setBusy(true);
    setError(null);
    try {
      await action();
    } finally {
      setBusy(false);
    }
  }

  async function enable() {
    if (!state) return;
    if (!(await confirm({
      title: "Ativar 'aparelho chama o servidor' nesta porta?",
      text:
        `O aparelho passa a discar para ${state.advertisedServerIp}:${state.port}. O IP e o DHCP dele não mudam agora. ` +
        "A porta só troca de modo se a conexão chegar em até 30 s; senão continua como está.",
      confirmLabel: "Ativar",
    })))
      return;
    await run(async () => {
      try {
        const r = await api.enablePhoneHome(controllerId);
        toastSuccess(r.alreadyActive ? "Esta porta já estava conectada pelo phone-home." : `Conectado pelo phone-home a partir de ${r.remoteIp}.`);
        onChanged();
      } catch (err) {
        setError(err instanceof ApiError ? err.message : "Falha ao ativar.");
      }
      await load();
    });
  }

  async function disable() {
    if (!(await confirm({
      title: "Voltar para o modo em que o servidor disca?",
      text: "O modo cliente do aparelho é desligado e o servidor volta a discar para o IP do cadastro. Com DHCP ligado, o IP pode mudar no próximo reinício.",
      confirmLabel: "Desativar",
      danger: true,
    })))
      return;
    await run(async () => {
      try {
        await api.disablePhoneHome(controllerId);
        toastSuccess("Phone-home desativado nesta porta.");
        onChanged();
      } catch (err) {
        const message = err instanceof ApiError ? err.message : "Falha ao desativar.";
        if (await confirm({
          title: "O aparelho não respondeu",
          text: `${message} Trocar só o cadastro mesmo assim? O aparelho continuará tentando discar até ser ajustado.`,
          confirmLabel: "Trocar só o cadastro",
          danger: true,
        })) {
          try {
            await api.disablePhoneHome(controllerId, true);
            toastSuccess("Cadastro trocado para o modo em que o servidor disca.");
            onChanged();
          } catch (e2) {
            toastError(e2 instanceof ApiError ? e2.message : "Falha ao desativar.");
          }
        }
      }
      await load();
    });
  }

  const serverOk = state?.serverEnabled && state.serverRunning;

  return (
    <div className="card" style={{ maxWidth: 640, marginTop: "1rem" }}>
      <h4 style={{ marginTop: 0 }}>Aparelho chama o servidor (phone-home)</h4>
      <p className="text-muted" style={{ marginTop: 0 }}>
        O aparelho abre a conexão com o servidor e é reconhecido pelo número de série — o IP dele deixa de importar e
        o cadastro acompanha o IP da conexão. Depois de ativo e conectado, dá para ligar o DHCP acima.
      </p>

      {error && <div className="alert alert-danger">{error}</div>}

      {!state ? (
        <p className="text-muted">Carregando...</p>
      ) : (
        <>
          {!serverOk && (
            <div className="alert" style={{ background: "#fffbeb", border: "1px solid #fde68a", color: "#92400e" }}>
              {state.serverEnabled
                ? `O servidor phone-home não conseguiu abrir a porta ${state.port} — veja o log do serviço.`
                : "O servidor phone-home está desligado (PhoneHome:Enabled no servidor)."}
            </div>
          )}

          <p style={{ margin: "0.25rem 0" }}>
            Modo nesta porta: <strong>{state.active ? "aparelho chama o servidor" : "servidor disca para o aparelho"}</strong>
          </p>
          <p style={{ margin: "0.25rem 0" }}>
            Conexão do aparelho:{" "}
            {state.session ? (
              <>
                <span className="pill pill-success">aberta</span> de <code>{state.session.remoteIp}</code> desde{" "}
                {when(state.session.connectedAtUtc)} · último contato {when(state.session.lastSeenUtc)}
              </>
            ) : (
              <span className={state.active ? "pill pill-warning" : "pill"}>nenhuma</span>
            )}
          </p>

          {(state.device || state.deviceError) && (
            <div className="expand-panel" style={{ margin: "0.5rem 0" }}>
              {state.device ? (
                <>
                  O aparelho diz: modo cliente <strong>{CLIENT_MODE[state.device.clientMode] ?? state.device.clientMode}</strong>, servidor{" "}
                  <code>{state.device.serverIp || "—"}</code>, {CONNECT_STATUS[state.device.connectStatus] ?? `estado ${state.device.connectStatus}`}, último
                  keep-alive {when(state.device.lastKeepaliveUtc)}.
                </>
              ) : (
                <span className="text-muted">Não foi possível perguntar ao aparelho: {state.deviceError}</span>
              )}
            </div>
          )}

          <div className="btn-group" style={{ marginTop: "0.5rem" }}>
            {!state.active && (
              <button className="btn btn-primary" onClick={enable} disabled={busy || !serverOk}>
                {busy && <span className="spinner" />}
                Ativar nesta porta
              </button>
            )}
            {state.active && (
              <button className="btn btn-danger-outline" onClick={disable} disabled={busy}>
                Desativar
              </button>
            )}
            <button className="btn btn-outline" onClick={() => run(() => load(true))} disabled={busy}>
              Verificar no aparelho
            </button>
          </div>
        </>
      )}
    </div>
  );
}
