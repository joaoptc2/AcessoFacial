using HospitalAccess.Domain.Enums;

namespace HospitalAccess.Gateway;

/// <summary>Evento de acesso normalizado, traduzido do "authentication record" do protocolo.</summary>
public sealed class DeviceAccessEvent
{
    public required string ControllerSerialNumber { get; init; }

    /// <summary>
    /// Chegou por uma conexão que o APARELHO abriu (phone-home). Quem grava só aceita se o
    /// controlador estiver nesse modo: a porta do servidor aceita qualquer um que diga um SN.
    /// </summary>
    public bool ViaPhoneHome { get; init; }
    public DateTime TimestampUtc { get; init; }
    public uint? UserCode { get; init; }

    /// <summary>Nº de série do registro no controlador — usado para deduplicar entre o push em tempo real e a coleta offline.</summary>
    public uint? RecordSerialNumber { get; init; }

    public AccessMethod Method { get; init; }
    public int RawEventCode { get; init; }
    public int? Direction { get; init; } // 1 = entrada, 2 = saída
    public bool Granted { get; init; }
}
