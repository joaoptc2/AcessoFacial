using DoNetDrive.Core;
using DoNetDrive.Core.Command;
using DoNetDrive.Protocol;
using HospitalAccess.Domain.Entities;
using HospitalAccess.Domain.Enums;

namespace HospitalAccess.Gateway.Connections;

/// <summary>
/// Monta o objeto de detalhe de comando (CommandDetail) do SDK para um controlador.
///
/// Baseado em TestClass.cs / FrmMain.cs do projeto de exemplo
/// (DoNetDrive.Protocol.Fingerprint.Test).
///
/// ConnectType.TCPClient confirmado via engenharia reversa do IL de
/// DoNetDrive.Protocol.dll (enum CommandDetailFactory/ConnectType tem exatamente
/// 3 membros: TCPClient=0, TCPServerClient=1, UDPClient=2). TCPClient (o padrão) = nós
/// discamos para o IP cadastrado. TCPServerClient = o CONTROLADOR discou para o nosso servidor
/// (modo "phone home", ver <see cref="PhoneHomeSessions"/>): o comando volta pela conexão que
/// ele abriu, identificada pela chave do canal — o IP cadastrado não é usado para falar com ele.
/// TestClass.cs só demonstra UDPClient, não copiar isso.
/// </summary>
public sealed class ControllerConnectionFactory
{
    private readonly IDeviceSecretDefaults? _secretDefaults;
    private readonly PhoneHomeSessions? _phoneHome;

    public ControllerConnectionFactory(IDeviceSecretDefaults? secretDefaults = null, PhoneHomeSessions? phoneHome = null)
    {
        _secretDefaults = secretDefaults;
        _phoneHome = phoneHome;
    }

    public INCommandDetail CreateCommandDetail(Controller controller)
    {
        // Senha de comunicação: a do controlador; vazia = a padrão global das Configurações.
        var password = string.IsNullOrEmpty(controller.CommunicationPassword)
            ? _secretDefaults?.DefaultCommunicationPassword
            : controller.CommunicationPassword;
        if (string.IsNullOrEmpty(password))
            throw new DeviceCommandException(
                $"Controlador '{controller.Name}' sem senha de comunicação: defina a senha padrão dos aparelhos " +
                "na tela de Configurações ou uma senha própria no cadastro do controlador.");

        // Phone-home: o "endereço" do SDK é a chave da conexão que o aparelho abriu (porta 0),
        // como no demo oficial (FrmMain.GetCommandDetail, modo TCP Server).
        var (address, port) = (controller.IpAddress, controller.Port);
        if (controller.ConnectionMode == ControllerConnectionMode.TcpServerClient)
        {
            var session = _phoneHome?.Get(controller.SerialNumber)
                ?? throw new DeviceCommandException(
                    $"O controlador '{controller.Name}' (SN {controller.SerialNumber}) está no modo 'aparelho chama o servidor' " +
                    "e não há conexão dele aberta agora — confira energia/rede e se o modo cliente TCP do aparelho aponta para este servidor.");
            (address, port) = (session.ConnectionKey, 0);
        }

        INCommandDetail cmdDtl;
        try
        {
            cmdDtl = CommandDetailFactory.CreateDetail(
                MapConnectType(controller.ConnectionMode),
                address,
                port,
                CommandDetailFactory.ControllerType.A33_Face,
                controller.SerialNumber,
                password);
        }
        catch (ArgumentException ex)
        {
            // O SDK valida o formato da senha/SN em set_Password/set_SN e lança ArgumentException
            // (ex.: "Password Is Error") ANTES de conectar. Causa comum: a senha de comunicação não
            // pôde ser descriptografada porque a chave da DataProtection mudou (redeploy sem chaveiro
            // persistido) — o valor lido é o texto cifrado, não a senha. Traduz para uma mensagem útil.
            throw new DeviceCommandException(
                $"Senha de comunicação inválida para o controlador '{controller.Name}' ({controller.IpAddress}:{controller.Port}). " +
                "Reentre a senha do controlador — se ela estava criptografada e a chave de proteção de dados foi perdida (redeploy), " +
                "as senhas antigas ficam indecifráveis e precisam ser cadastradas de novo.", ex);
        }

        cmdDtl.Timeout = controller.TimeoutMs;
        cmdDtl.RestartCount = controller.RestartCount;
        return cmdDtl;
    }

    /// <summary>
    /// Detalhe para responder ao keep-alive/teste de conexão de uma conexão phone-home que ainda
    /// pode não pertencer a nenhum controlador cadastrado. Senha "FFFFFFFF", como o demo oficial
    /// (FrmMain.SendCallblack) — é uma resposta, o aparelho não a confere.
    /// </summary>
    public INCommandDetail CreatePhoneHomeReplyDetail(string connectionKey, string serialNumber)
    {
        var cmdDtl = CommandDetailFactory.CreateDetail(
            CommandDetailFactory.ConnectType.TCPServerClient,
            connectionKey,
            0,
            CommandDetailFactory.ControllerType.A33_Face,
            serialNumber,
            "FFFFFFFF");
        cmdDtl.Timeout = 3000;
        cmdDtl.RestartCount = 1;
        return cmdDtl;
    }

    private static CommandDetailFactory.ConnectType MapConnectType(ControllerConnectionMode mode) => mode switch
    {
        ControllerConnectionMode.TcpServerClient => CommandDetailFactory.ConnectType.TCPServerClient,
        ControllerConnectionMode.Udp => CommandDetailFactory.ConnectType.UDPClient,
        _ => CommandDetailFactory.ConnectType.TCPClient,
    };

    /// <summary>
    /// Monta um CommandDetail de broadcast UDP para descoberta de controladores desconhecidos
    /// na rede local (SN "0000000000000000" e senha "FFFFFFFF" são os valores especiais de
    /// broadcast usados pelo próprio SDK — ver FrmMain.cs/SearchCommandDetail do projeto de
    /// exemplo). Não validado contra hardware real.
    /// </summary>
    public INCommandDetail CreateBroadcastDetail(int udpPort)
    {
        var cmdDtl = CommandDetailFactory.CreateDetail(
            CommandDetailFactory.ConnectType.UDPClient,
            "255.255.255.255",
            udpPort,
            CommandDetailFactory.ControllerType.A33_Face,
            "0000000000000000",
            "FFFFFFFF");

        cmdDtl.Timeout = 2000;
        cmdDtl.RestartCount = 1;
        return cmdDtl;
    }
}
