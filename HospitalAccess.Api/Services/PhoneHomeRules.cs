using HospitalAccess.Domain.Enums;
using ControllerEntity = HospitalAccess.Domain.Entities.Controller;

namespace HospitalAccess.Api.Services;

/// <summary>
/// O que fazer com o cadastro quando um aparelho conecta no servidor phone-home. Só porta
/// cadastrada no modo phone-home tem o IP atualizado pela conexão: numa porta em que o servidor
/// disca, o IP cadastrado é quem manda, e mudá-lo por baixo apontaria os comandos para outro lugar.
/// </summary>
public static class PhoneHomeRules
{
    public enum Outcome { UnknownDevice, NotPhoneHomeMode, SameIp, IpChanged }

    public static Outcome Decide(ControllerEntity? controller, string remoteIp)
    {
        if (controller is null) return Outcome.UnknownDevice;
        if (controller.ConnectionMode != ControllerConnectionMode.TcpServerClient) return Outcome.NotPhoneHomeMode;
        return string.Equals(controller.IpAddress, remoteIp, StringComparison.Ordinal) ? Outcome.SameIp : Outcome.IpChanged;
    }

    /// <summary>
    /// Evento empurrado por conexão phone-home só vale para porta que está nesse modo: a porta do
    /// servidor aceita qualquer máquina da rede que diga um SN, e uma porta no modo em que o
    /// servidor disca não tem sessão para "defender" — sem isto, dava para gravar acesso falso no
    /// log de auditoria de qualquer porta. O que for descartado aqui a coleta offline recupera do
    /// próprio aparelho.
    /// </summary>
    public static bool AcceptsPushedEvent(bool viaPhoneHome, ControllerConnectionMode? controllerMode) =>
        !viaPhoneHome || controllerMode == ControllerConnectionMode.TcpServerClient;
}
