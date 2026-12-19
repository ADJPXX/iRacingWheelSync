# Auditoria de confiabilidade do iRacingWheelSync

## 1. Arquitetura antes das correções

Revisão de origem `90ee1fa968668a5f25d16bc6685ff85deb2a42d8`, no Windows. A análise cobre as três classes de produção, o projeto, a solução, a documentação e o workflow de release. O ícone e os metadados da IDE não executam lógica do monitor.

### Entradas e saídas

| Entrada | Trabalho e destino |
| --- | --- |
| Executável Windows, `Program.Main` | Resolve a pasta especial Documentos e o perfil pessoal `iRacing\profiles\controls\Baseline`. Após cada espera de três segundos, consulta a tabela local de processos. Com a UI, o simulador DX11 ou o simulador legado abertos, aguarda o próximo ciclo. |
| DirectInput, chamado pelo processo | Enumera controladores conectados. O código original usa uma enumeração para o produto e uma segunda para a instância. É comunicação local com o Windows e o driver. |
| Perfil no disco | Lê texto de `joyCalib.yaml` e, se o GUID divergir, regrava o YAML, lê `controls.cfg`, substitui as ocorrências binárias do GUID e regrava o CFG. |
| Diagnósticos | Escreve no console e anexa registros em `iRacingWheelSyncLog.log`, ao lado do executável. `NotificationService.Send` inicia um PowerShell filho que chama o Windows Runtime para exibir o toast. |
| Build e publicação | O SDK restaura pacotes do NuGet. O workflow manual do GitHub Actions compila para `win-x64` e envia o executável a uma release. O monitor em execução não faz chamadas HTTP, não abre sockets e não recebe requisições. |

### Estado compartilhado e ciclo de vida

O laço original é síncrono. `lastState`, `wasRunningWarningShown`, as listas locais e os buffers não circulam entre threads do aplicativo. Eles suprimem avisos repetidos. A concorrência relevante ocorre entre o monitor, outra cópia dele, o iRacing, editores de arquivo, o driver e os filhos PowerShell. Todos podem mudar de estado entre duas chamadas sucessivas. O nome fixo do log também é compartilhado por instâncias executadas a partir da mesma pasta.

O campo estático `Program.Dinput` mantém um objeto COM durante a vida do processo. Cada chamada a `Process.GetProcesses()` devolve objetos descartáveis, assim como `Process.Start`. Os métodos estáticos de `File` abrem e fecham seus próprios streams. No código original não há timers, inscrições em eventos, tasks de aplicação nem tokens de cancelamento.

### Dependências críticas

```text
Main → lista de processos → leitura do YAML → DirectInput → associação produto/instância
    → comparação → escrita do YAML → leitura e escrita do CFG → aviso de sucesso
Main → log no disco
Main → PowerShell → Windows Runtime → toast
catch de Main → mesmo log e mesmo lançador de notificações
workflow_dispatch → SDK/NuGet → publish win-x64 → release do GitHub
```

A comparação do ciclo seguinte depende do YAML escrito no ciclo anterior. A notificação de sucesso depende das duas escritas. O tratamento de exceções chama os mesmos serviços de diagnóstico usados no caminho normal. Esses três vínculos determinam como uma falha se propaga.

## 2. Achados, cenários e regressões

As linhas abaixo são da revisão de origem. Todos os caminhos de origem são relativos a `E:\Repositories\C#\iRacingWheelSync\`. Cada cenário indica a ordem dos eventos e cada nome de teste aponta para um método completo da solução corrigida.

| ID e severidade | Arquivo, método e linhas originais | Sequência que dispara a falha | Teste de regressão |
| --- | --- | --- | --- |
| 01 **[CRÍTICO]** | `Program.cs`, `Program.Main`, 120–142 e 160–182 | 1. O GUID do volante muda. 2. O YAML é gravado. 3. O CFG está bloqueado, a escrita falha ou o processo morre. 4. O ciclo seguinte compara somente o YAML e anuncia igualdade com o CFG desatualizado. Uma interrupção durante `WriteAllText/Bytes` também pode truncar o arquivo de destino. | `LockedSecondFileLeavesBothFilesUntouchedAndReleasesFirstHandle`, `IoErrorAfterFirstWriteRollsBackImmediatelyEvenWhenPlannerMutatesInputs`, `KillingTheOwnerBetweenFlushesReleasesBothLocksAndNextProcessCycleFinishesThePair` |
| 02 **[ALTO]** | `Program.cs`, `Program.Main`, 54–70 e 160–176 | 1. A lê o perfil. 2. Um segundo monitor ou editor altera o YAML ou o CFG. 3. A grava bytes calculados a partir da leitura anterior e descarta a edição intermediária. Se o arquivo desaparece após `Exists`, a verificação também perde validade. | `SharingViolationsSerializeCompetingInstancesWhilePlannerIsBlocked`, `ExternalEditAfterCrashIsPreservedAndJournalRetained`, `MissingSecondFileIsRetryableAndReleasesFirstHandle` |
| 03 **[ALTO]** | `Program.cs`, `Program.Main`, 31–49 e 160–176 | 1. O processo do iRacing está ausente na primeira consulta. 2. O usuário o inicia enquanto o monitor descobre o volante. 3. O monitor prossegue com a escrita enquanto o simulador abre o perfil. | `ProcessStartingDuringPlanningPreventsBothWrites`, `NewJournalIsWithdrawnWhenCommitGateCloses` |
| 04 **[ALTO]** | `Program.cs`, `Program.GetActiveProductGuid`, 207–224, e `Program.GetConfiguredInstanceGuid`, 242–253 | 1. O registro A contém uma instância. 2. O registro B traz o produto alvo e omite a instância. 3. A expressão atravessa a fronteira e associa A a B. Um produto em comentário pode selecionar um periférico indevido. Chaves em outra ordem e aspas duplas também ocultam entradas válidas. | `NeverPairsInstanceFromOneDeviceWithProductFromAnother`, `CommentsAndUnrelatedMappingsCannotSelectAnAttachedDevice`, `ReorderedKeysAndNestedDecoysUpdateOnlyTheSelectedInstance` |
| 05 **[ALTO]** | `Program.cs`, `Program.Main`, 156–162 | 1. Uma anotação ou outro campo contém o GUID da instância antiga. 2. Uma troca de volante requer migração. 3. O `Replace` global também sobrescreve a anotação ou campo alheio. | `ReorderedKeysAndNestedDecoysUpdateOnlyTheSelectedInstance` |
| 06 **[ALTO]** | `Program.cs`, `Program.GetCurrentInstanceGuid`, 227–239, e `Program.GetConfiguredInstanceGuid`, 242–253 | 1. Dois dispositivos do mesmo modelo estão ligados, ou há registros duplicados no YAML. 2. A primeira correspondência física e a primeira do arquivo representam instâncias diferentes. 3. A migração passa os vínculos de um dispositivo para o outro. | `TwoConnectedInstancesOfTheSameProductAreAmbiguousInEitherOrder`, `DuplicateProductOrConflictingInstanceOwnersLeaveBothFilesUntouched` |
| 07 **[ALTO]** | `Program.cs`, `Program.Main`, 120–142, 168–182, e `Program.ReplaceBytes`, 257–280 | 1. O CFG está vazio, truncado ou não contém o vínculo esperado. 2. O algoritmo encontra zero substituições e devolve o buffer. 3. O programa grava o YAML e anuncia sucesso. Se o YAML já coincide, anuncia igualdade sem sequer ler o binário. | `MissingBinaryReferenceNeverReportsSuccessEvenWhenYamlAlreadyMatches` |
| 08 **[MÉDIO]** | `Program.cs`, `Program.Main`, 68 e 160–162 | 1. O YAML usa UTF-16/32 com BOM, UTF-8 com BOM ou contém uma sequência inválida. 2. A leitura converte o conteúdo em string. 3. A regravação em UTF-8 sem BOM muda a representação e pode persistir caracteres de substituição. | `PreservesEncodingPreambleLineEndingsAndUnrelatedText`, `InvalidEncodingAndTruncatedCodeUnitsAreRejected` |
| 09 **[MÉDIO]** | `Program.cs`, `Program.GetActiveProductGuid`, 207–222, e `Program.GetCurrentInstanceGuid`, 227–239 | 1. O produto é escolhido na primeira enumeração. 2. O dispositivo sai ou é trocado por outro do mesmo produto. 3. O segundo inventário produz ausência ou outra instância para uma decisão iniciada com o primeiro. | `PollRetriesFailedInitializationThenUsesOneHardwareSnapshotForBothGuids` |
| 10 **[ALTO]** | `Program.cs`, inicializador `Program.Dinput`, 9, e `Program.GetActiveProductGuid`, 209 | 1. A criação nativa falha no primeiro acesso. 2. O inicializador de tipo falha. 3. Mesmo após a recuperação do driver, esse campo estático não pode ser reinicializado no mesmo processo. No caminho de sucesso, o objeto COM fica sem descarte explícito. | `NativeSessionIsReleasedOnSuccessAndFailure`, `PollRetriesFailedInitializationThenUsesOneHardwareSnapshotForBothGuids` |
| 11 **[MÉDIO]** | `Program.cs`, `Program.Main`, 31–34 | 1. A cada ciclo, todos os processos do sistema são enumerados. 2. O predicado termina ao encontrar o primeiro correspondente. 3. Os objetos `Process` do lote inteiro ficam sem `Dispose`. A liberação de quaisquer recursos adquiridos por esses objetos deixa de ser determinística. | `EveryMatchingProcessIsDisposedEvenWhenTheFirstIsEnough` |
| 12 **[ALTO]** | `LogService.cs`, `LogService.AddLog`, 7–12, e `LogService.CheckLogFile`, 15–20; `Program.cs`, `Program.Main`, 23 e 190–201 | 1. O executável está em diretório sem permissão de escrita ou o log está bloqueado. 2. A inicialização ou o registro de um erro lança exceção. 3. No segundo caso, o próprio `catch` tenta usar o mesmo log e uma nova exceção encerra o monitor. | `LockedPrimaryUsesFallbackAndResumesAfterRelease`, `FailureOfBothLogFilesAndStderrDoesNotEscape` |
| 13 **[MÉDIO]** | `LogService.cs`, `LogService.CheckLogFile`, 15–20 | 1. Duas instâncias veem o log ausente. 2. Uma cria o arquivo e escreve a primeira mensagem. 3. A outra executa `File.Create` e trunca a mensagem já gravada. | `ConcurrentCreationAndAppendPreserveEveryEntry` |
| 14 **[ALTO]** | `NotificationService.cs`, `NotificationService.Send`, 7–23; `Program.cs`, `Program.Main`, 196 | 1. Uma mensagem de erro contém um caminho com apóstrofo. 2. A interpolação insere o texto no código PowerShell. 3. O interpretador interpreta o conteúdo como parte do comando, podendo rejeitar o script ou alterar seu sentido. | `QuotesNewlinesAndUnicodeTravelOnlyAsMessageData` |
| 15 **[ALTO]** | `NotificationService.cs`, `NotificationService.Send`, 17–23; `Program.cs`, `Program.Main`, 182 e 196 | 1. Um toast inicia PowerShell. 2. O filho trava ou termina com erro; o retorno de `Start` é abandonado. 3. Novos avisos podem acumular filhos, e os resultados ficam desconhecidos. Se o executável não puder iniciar, repetir `Send` no `catch` também pode encerrar o monitor. | `TimeoutAndCancellationReapTheLaunchedProcess`, `NonzeroChildExitIsReported`, `NotificationFailureIsLoggedOnceAndCancellationSkipsLaunch` |
| 16 **[BAIXO]** | `NotificationService.cs`, `NotificationService.Send`, 9–15 | 1. Ocorre um erro ou o perfil já está sincronizado. 2. O primeiro campo do toast informa o estado real. 3. O segundo afirma que o arquivo acabou de ser sincronizado. | `QuotesNewlinesAndUnicodeTravelOnlyAsMessageData` |
| 17 **[MÉDIO]** | `Program.cs`, `Program.Main`, 190–201 | 1. Ocorre um erro de leitura. 2. O estado vira `Error`. 3. O próximo ciclo falha por outra causa, que fica invisível até uma mudança de estado. | `DistinctConsecutiveErrorsAreVisibleAndRetryDelayResetsAfterRecovery` |
| 18 **[MÉDIO]** | `Program.cs`, `Program.Main`, 13–17 | 1. O Windows não devolve a pasta Documentos. 2. A combinação com string vazia produz um caminho relativo. 3. Se o diretório corrente tiver um perfil com a mesma subpasta, esse outro perfil pode ser modificado. | `UnavailableDocumentsNeverSelectsAProfileInTheWorkingDirectory` |
| 19 **[MÉDIO]** | `Program.cs`, `Program.Main`, 25–29 e 160–176 | 1. O usuário precisa encerrar o monitor. 2. A espera não admite cancelamento e o laço não possui saída normal. 3. O encerramento forçado pode coincidir com a gravação. | `ShutdownInterruptsDelayWithoutOpeningFilesOrWaitingThreeSeconds`, `CancellationDuringPlanningAndBeforeEntryLeaveNoTransaction`, `CancellationAfterFirstFlushCompletesBothFiles` |
| 20 **[MÉDIO]** | `Program.cs`, `Program.Main`, 68 e 168–176, e `Program.ReplaceBytes`, 257–280 | 1. Um dos arquivos locais tem tamanho anormal. 2. O programa aloca todo o conteúdo. 3. A conversão de texto, a lista de bytes e a cópia final ampliam a pressão de memória e podem impedir que o monitor continue. | `OversizedProfileIsRefusedBeforePlanning`, `JournalEntryWithImpossibleLengthIsRefused` |
| 21 **[ALTO]** | `Program.cs`, `Program.Main`, 168–182, e `Program.ReplaceBytes`, 257–280 | 1. Um CFG contém os bytes do GUID em metadados ou num registro seguido de uma região truncada. 2. A busca ignora os comprimentos e o tipo dos campos. 3. Substitui metadados ou confirma a migração de um arquivo inválido. | `UpdatesEachAxisAndButtonSlotPreservingMetadataAndUnrelatedBytes`, `TruncatedOrUnsupportedControlsRejectEvenWhenTheyContainTheCompleteGuid`, `ConflictingBinaryProductPreventsEvenAPartialMigration` |

## 3. Correções implementadas

| Achados | Causa raiz e alteração nas classes completas |
| --- | --- |
| 01–03 | A verificação dos processos, a leitura e as escritas pertenciam a instantes distintos. `ProfileStore.Synchronize` abre os dois arquivos com compartilhamento exclusivo em ordem fixa, valida o plano e consulta o estado do jogo antes de iniciar a escrita. Publica um diário com as duas versões de cada arquivo antes de gravar. |
| 01 | `ProfileStore` tenta reverter uma falha de I/O ainda sob os mesmos bloqueios. Se a reversão falhar, preserva o diário. Após interrupção, um novo processo verifica tamanhos e hashes SHA-256 e reconcilia o par antes de uma nova comparação de GUIDs. |
| 04–08 | A regex e a substituição global desconheciam a estrutura dos registros. `Calibration.Plan` valida o YAML, associa produto e instância dentro do mesmo item e modifica apenas os bytes do escalar selecionado. Ambiguidade, codificação inválida ou ausência de vínculo impedem a escrita. |
| 09–11 | A descoberta física estava separada em duas enumerações e a sessão nativa era estática. `WindowsDevices.ReadSnapshot` cria e descarta a sessão em cada captura e materializa produto e instância juntos. `WindowsDevices.IsIRacingRunning` procura os três nomes relevantes e descarta todos os resultados. |
| 12–13 | O log usava criação destrutiva após `Exists` e podia lançar no caminho de erro. `LogService` abre diretamente em append, serializa os escritores locais e usa tentativas limitadas na disputa por compartilhamento. Após falha, tenta o log em `LocalApplicationData` e a saída de erro. |
| 14–16 | O texto dinâmico, o código PowerShell e o ciclo de vida do filho estavam misturados. `NotificationService.SendAsync` passa a mensagem no ambiente de um filho iniciado com um script fixo e um único campo de texto. Aguarda a saída, verifica o código, limita o tempo a cinco segundos e libera o objeto de processo. |
| 17–20 | `WheelMonitor` distingue erros pelo tipo e pela mensagem, faz novas tentativas com espera de até 30 segundos e atende cancelamento. `Program.ProfileDirectory` exige uma pasta absoluta. `ProfileStore` limita alocações a 4 MiB por imagem de YAML e 32 MiB por imagem de CFG, inclusive ao validar o diário. |
| 21 | O algoritmo original desconhecia os registros do CFG. `Calibration.UpdateControls` percorre os registros GFCC 20/LRTC 8 e valida comprimento, tipo de vínculo e produto. Só altera os 16 bytes da instância nos campos reconhecidos de eixo e botão. |

### Compatibilidade verificada

Um mesmo produto com um vínculo já atualizado e outro apontando para uma terceira instância exige inspeção. O monitor preserva o perfil nesse caso, inclusive se o YAML já coincidiu com o hardware. A regressão é `AnotherBoundInstanceOfThisProductPreventsPartialMigrationAndFalseEqual`.

A leitura autorizada do `controls.cfg` pessoal encontrou GFCC 20/LRTC 8, 30.584 bytes e 369 registros. O bloco termina exatamente no fim do arquivo. O teste `UnpaddedV20EndsAtTheLastBindingAndRemainsUnpadded` cobre essa variante. Há também capturas com dois bytes de preenchimento. O monitor reconhece ambas. Essa inspeção leu o CFG sem gravar no perfil e sem coletar os identificadores para o relatório.

O formato binário foi inferido de implementações e amostras públicas. A decodificação cobre os tipos observados de registro e recusa uma versão ou estrutura desconhecida. Uma captura antiga GFCC 12/LRTC 3 exibe um layout diferente. O YAML esperado contém a sequência `CalibrationInfo.DeviceList`. A leitura aceita entradas legadas sem produto utilizável, valida os campos e recusa aliases, âncoras, tags explícitas e aninhamento acima de 64. [Codec de referência](https://github.com/dillonkirsch/iracing-tracker/blob/master/src/irtracker/gfcc/codec.py) · [CFG com preenchimento](https://github.com/dillonkirsch/iracing-tracker/blob/a8e03917e0e6b5cc6a1001d62394ce623725178d/tests/corpus/controls.cfg) · [Perfil distribuído para Baseline](https://guiracing.app/en/downloads/) · [Exemplo de calibração](https://github.com/rosskevin/iracing/blob/master/joyCalib.yaml) · [CFG histórico](https://github.com/wopian/iracing/blob/master/setups/mercedesamggt3/controls.cfg)

### Condições de recuperação

O arquivo `.iRacingWheelSync.pending` fica no mesmo diretório do perfil. Sua criação usa um arquivo temporário, flush para disco e renomeação no mesmo volume. Um arquivo temporário incompleto, sozinho, precede qualquer gravação autorizada. A atualização e a reversão confirmam as gravações com `Flush(true)`. Se o diário não puder ser removido, o ciclo seguinte valida os arquivos novamente. Alterações externas incompatíveis e diários danificados preservam os arquivos para inspeção.

Existem dois caminhos no sistema de arquivos. Se o monitor morrer depois do primeiro flush, o Windows libera os bloqueios e outro programa pode observar o par parcial até a recuperação. O teste com um filho encerrado à força verifica exatamente essa janela. A consulta à lista de processos tampouco impede que o iRacing seja aberto depois da última sondagem. Os bloqueios protegem o acesso concorrente aos arquivos enquanto o monitor está vivo. Uma edição externa idêntica a um prefixo de uma escrita pendente é indistinguível dessa escrita. A persistência física após falta de energia depende do sistema de arquivos, controlador e cache do dispositivo.

## 4. Suíte automatizada

O projeto `tests/iRacingWheelSync.Tests.csproj` usa xUnit 2.9.3 e NSubstitute 5.3.0. Os testes que exercitam compartilhamento, flush, processos e recuperação usam o Windows e arquivos temporários reais. Os testes de seleção e monitoramento controlam o inventário, as falhas do driver, o estado do jogo e a passagem do tempo. A suíte pode ser executada com o simulador fechado ou aberto sem tocar no perfil pessoal.

Validação em Windows x64, .NET SDK 10.0.403, configuração Release, em 28 de novembro de 2026. Resultado da suíte integrada: **71 aprovados, zero falhas e zero ignorados**. A execução também confirmou que o processo de teste perdeu os bloqueios após o encerramento forçado e que a recuperação pôde concluir a segunda gravação.

| Arquivo de teste | Evidência verificada |
| --- | --- |
| `tests/CalibrationTests.cs` | YAML nulo, vazio, inválido, duplicado e reordenado, campos em comentários, instâncias ambíguas, GUIDs ausentes e preservação de seis combinações de codificação e BOM. |
| `tests/ProfileStoreTests.cs` | Duas instâncias concorrentes, 48 tentativas paralelas contra o detentor do bloqueio, edição externa, arquivos ausentes/bloqueados/somente leitura, reversão, flush com erro, cancelamento antes e depois da primeira escrita e diário danificado. |
| `tests/ProcessRecoveryTests.cs` | Processo Windows separado detém os dois arquivos, grava o YAML e sinaliza seu PID; o teste confirma o bloqueio, encerra esse filho, observa o par parcial e exige recuperação do CFG pelo diário. |
| `tests/MonitorTests.cs` | Nomes de processos, descarte dos recursos, reinicialização após erro no driver, migração integrada, diagnóstico de falhas sucessivas, espera e cancelamento. |
| `tests/DiagnosticsTests.cs` | 80 tarefas concorrentes com log, caminhos de contingência, texto arbitrário no toast, falha de lançamento, saída com erro e encerramento de filhos reais com confirmação de fechamento do handle. |

```powershell
dotnet restore .\iRacingWheelSync.sln
dotnet build .\iRacingWheelSync.sln -c Release --no-restore
dotnet test .\iRacingWheelSync.sln -c Release --no-build
```

A prioridade entre periféricos distintos continua sendo a primeira correspondência da enumeração DirectInput, conforme o comportamento original. O perfil `Baseline`, os nomes dos três processos e a espera normal de três segundos fazem parte da configuração pessoal. A suíte verifica um inventário controlado; reconhecimento pelo simulador com o volante físico e exibição visual de toast dependem de uma sessão interativa com esses recursos.
