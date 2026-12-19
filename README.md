# iRacingWheelSync

Utilitário para Windows que sincroniza o GUID da instância do volante entre os arquivos de controle do iRacing e o dispositivo atualmente conectado ao computador. Isso ajuda o iRacing a reconhecer o volante quando o `InstanceGUID` muda.

## Como funciona

- Verifica a cada 3 segundos se a interface ou o simulador do iRacing está em execução. Enquanto algum deles estiver aberto, aguarda antes de acessar os arquivos.
- Lê os dispositivos de controle conectados pelo DirectInput e procura um `ProductGUID` já registrado nas configurações do iRacing.
- Compara o `InstanceGUID` atual do dispositivo com o GUID configurado.
- Se os GUIDs forem diferentes e o vínculo puder ser identificado, atualiza o campo `InstanceGUID` do dispositivo em `joyCalib.yaml` e as referências correspondentes em `controls.cfg`. Os dois arquivos ficam bloqueados durante a operação.
- Registra eventos em `iRacingWheelSyncLog.log`, no diretório do executável, e mostra notificações do Windows em situações relevantes.

Se os GUIDs já forem iguais, o monitor confirma a referência no CFG. Quando um arquivo está em uso ou ocorre erro de I/O, o intervalo entre tentativas aumenta até 30 segundos. Um ciclo normal restabelece a espera de três segundos. Se o log principal estiver indisponível, o monitor tenta gravar em `%LOCALAPPDATA%\iRacingWheelSync\iRacingWheelSyncLog.log`.

## Requisitos

- Windows.
- .NET 10 SDK para compilar o projeto.
- Um volante conectado e reconhecido pelo DirectInput.
- Os arquivos de configuração do iRacing existentes em `Documentos\iRacing\profiles\controls\Baseline`:
  - `joyCalib.yaml`
  - `controls.cfg`
- O volante já configurado pelo iRacing para que seu `ProductGUID` esteja presente em `joyCalib.yaml`.

O projeto usa Vortice.DirectInput 3.8.3 para acessar o hardware e YamlDotNet 16.3.0 para ler a calibração.

## Compilar e executar

Na pasta do repositório, restaure os pacotes e compile em Release:

```powershell
dotnet restore .\iRacingWheelSync.sln
dotnet build .\iRacingWheelSync.sln -c Release
dotnet test .\iRacingWheelSync.sln -c Release
```

Para iniciar pelo SDK:

```powershell
dotnet run --project .\iRacingWheelSync.csproj
```

Também é possível abrir a solução `iRacingWheelSync.sln` no Visual Studio ou Rider e executar o projeto. Inicie o programa com o volante conectado e feche a interface e o simulador do iRacing para permitir a sincronização. O utilitário permanece em execução e verifica o estado continuamente; para encerrá-lo, finalize o processo pelo Gerenciador de Tarefas.

## Release do Windows

O workflow manual em `.github/workflows/release.yml` restaura e publica uma versão `win-x64` autocontida em arquivo único. Para usá-lo no GitHub, abra **Actions**, selecione **Build Release** e execute **Run workflow**. O workflow cria uma release com o executável `iRacingWheelSync.exe`.

## Arquivos do projeto

| Arquivo | Responsabilidade |
| --- | --- |
| `Program.cs` | Entrada da aplicação, detecção do iRacing e captura dos dispositivos DirectInput. |
| `WheelMonitor.cs` | Ciclo de monitoramento, transições de estado e novas tentativas. |
| `Calibration.cs` | Seleção do dispositivo, leitura do YAML e planejamento da atualização. |
| `ProfileStore.cs` | Bloqueio do perfil, gravação do par de arquivos e recuperação após falhas. |
| `tests/` | Testes xUnit de regressão, concorrência, I/O e encerramento entre gravações. |
| `AUDITORIA.md` | Mapa da arquitetura, severidade, cenários de falha, correções e evidência de teste. |
| `LogService.cs` | Criação e escrita do arquivo de log ao lado do executável. |
| `NotificationService.cs` | Exibição de notificações toast do Windows. |
| `iRacingWheelSync.csproj` | Configuração do aplicativo .NET 10, ícone e dependência DirectInput. |
| `.github/workflows/release.yml` | Publicação manual do executável autocontido para Windows x64. |
| `Resources/fwheel.ico` | Ícone do aplicativo. |

## Observações

- O diretório `Baseline` é fixo no código; não há opção de linha de comando ou configuração para escolher outro perfil.
- Antes de alterar o par, o monitor grava `.iRacingWheelSync.pending` no perfil com as imagens anteriores e planejadas. Um encerramento forçado pode deixar esse arquivo no disco. Feche o iRacing e reinicie o monitor para que ele retome a operação.
- Se o log indicar conflito com uma edição externa ou diário danificado, guarde uma cópia do YAML, do CFG e do diário antes de reconciliar os arquivos. Um backup pessoal do perfil continua útil, pois o diário é temporário.
- O limite aceito é de 4 MiB para o YAML e 32 MiB para o CFG. A detecção de dois dispositivos do mesmo produto com instâncias diferentes suspende a migração. O log identifica perfis ambíguos ou inconsistentes.
- A migração reconhece o formato binário GFCC versão 20 com bloco LRTC versão 8, com ou sem os dois espaços finais observados nos perfis. Só os campos de instância de eixos e botões são modificados. Em formatos desconhecidos ou vínculos conflitantes, o monitor aguarda um perfil que possa validar.
