# PCBS Coop Mod

Mod cooperativo (BepInEx 5) para o **PC Building Simulator** (Unity 2018.4, Mono).
Projeto em desenvolvimento por fases; cada fase só avança depois de testada com amigos.

## Estado

| Fase | O que faz | Situação |
|---|---|---|
| 1 | Presença: ver os amigos (avatar + nome) no workshop | testado |
| 2A | Carteira compartilhada (dinheiro e Rep), o host manda | OK |
| 2B | Inventário compartilhado (compra, entrega, venda, instalar peça) | em teste (v2.3) |
| 2C | Jobs | pendente |
| 2D | E-mails | pendente |
| 3 | Peças físicas e bancadas | pendente |
| 4 | Parafusos, cabos, benchmark | pendente |

## Como funciona

- Rede UDP própria (sem dependências): um jogador é o **host** (F8), os outros **entram** (F9) pelo IP do host.
  Para jogar pela internet use uma rede virtual (ZeroTier, Radmin VPN ou Tailscale).
- **F10** sai, **F7** esconde o painel.
- O host é a autoridade do dinheiro: pedidos dos amigos chegam ao host (com confirmação e reenvio),
  que aplica e devolve o valor oficial.
- Patches com Harmony em `CareerStatus.AddCash / SpendCash / AddKudos` (carteira) e `AddItemToInventory / RemoveItemFromInventory` (inventário).
- Dinheiro e inventário vão por canais diferentes: UDP para posição e carteira; TCP (`Reliable.cs`) para o inventário, que não pode se perder. A porta 27015 precisa estar liberada em UDP e TCP.

## Compilar

Requisitos: .NET SDK, o jogo instalado com o BepInEx 5.4.x (x64) e o caminho do jogo em `GameDir` no `PCBSCoop.csproj`.

```powershell
dotnet build -c Release
```

A DLL é copiada para `BepInEx\plugins\PCBSCoop` do jogo.

## Instalador para amigos

A pasta `Instalador/` tem os scripts (`instalar.ps1`, `INSTALAR (clique aqui).bat`, `DESINSTALAR.bat`).
O pacote final precisa de uma pasta `payload/` com o BepInEx 5.4.23.6 win x64
(https://github.com/BepInEx/BepInEx/releases) e `payload/plugin/PCBSCoop.dll`; ela não é versionada aqui.
O instalador acha o jogo sozinho, ou aceita o caminho digitado ou a pasta arrastada no `.bat`.

## Observações para quem for mexer

O runtime do Unity 2018 é estilo .NET 3.5: evite `HashSet`, `Action<>` com 2+ parâmetros e outros tipos só do net40
(causam `TypeLoadException` ao carregar o plugin).

## Aviso

Projeto de fãs, sem vínculo com os criadores do jogo. É necessário ter o jogo original. Use em saves de teste.
