namespace HospitalAccess.Gateway.Connections;

/// <summary>Uma conexão aberta PELO aparelho no nosso servidor TCP (modo "aparelho chama o servidor").</summary>
/// <param name="ConnectionKey">Chave do canal no SDK — é por ela que os comandos voltam pela mesma conexão.</param>
/// <param name="RemoteIp">IP de origem da conexão: com DHCP, é o IP atual do aparelho.</param>
public sealed record PhoneHomeSession(
    string SerialNumber,
    string ConnectionKey,
    string RemoteIp,
    DateTime ConnectedAtUtc,
    DateTime LastSeenUtc);

/// <summary>
/// Quem está conectado no servidor phone-home, por número de série. A conexão TCP chega sem
/// identificação; o SN só aparece no primeiro pacote que o aparelho manda (keep-alive 0x22 ou
/// teste de conexão 0xA0) — é aí que a sessão nasce. Thread-safe; o relógio entra por parâmetro.
/// </summary>
public sealed class PhoneHomeSessions
{
    private readonly object _lock = new();
    private readonly Dictionary<string, PhoneHomeSession> _bySerial = new(StringComparer.Ordinal);

    /// <summary>
    /// Registra atividade do aparelho <paramref name="serialNumber"/> na conexão
    /// <paramref name="connectionKey"/>. Devolve a sessão ANTERIOR desse SN (null = primeira vez),
    /// para o chamador perceber conexão nova ou IP trocado.
    /// </summary>
    public PhoneHomeSession? Touch(string serialNumber, string connectionKey, string remoteIp, DateTime nowUtc)
    {
        lock (_lock)
        {
            _bySerial.TryGetValue(serialNumber, out var previous);
            var connectedAt = previous is not null && previous.ConnectionKey == connectionKey
                ? previous.ConnectedAtUtc
                : nowUtc;
            _bySerial[serialNumber] = new PhoneHomeSession(serialNumber, connectionKey, remoteIp, connectedAt, nowUtc);
            return previous;
        }
    }

    public PhoneHomeSession? Get(string serialNumber)
    {
        lock (_lock)
        {
            return _bySerial.TryGetValue(serialNumber, out var session) ? session : null;
        }
    }

    /// <summary>Conexão fechou: esquece o(s) SN que estavam nela. Devolve os SNs removidos.</summary>
    public IReadOnlyList<string> RemoveByConnection(string connectionKey)
    {
        lock (_lock)
        {
            var gone = _bySerial.Values.Where(s => s.ConnectionKey == connectionKey).Select(s => s.SerialNumber).ToList();
            foreach (var sn in gone) _bySerial.Remove(sn);
            return gone;
        }
    }

    /// <summary>Sessões sem nenhum pacote há mais de <paramref name="idleTimeout"/> (conexão meio-aberta).</summary>
    public IReadOnlyList<PhoneHomeSession> Idle(DateTime nowUtc, TimeSpan idleTimeout)
    {
        lock (_lock)
        {
            return _bySerial.Values.Where(s => nowUtc - s.LastSeenUtc > idleTimeout).ToList();
        }
    }
}
