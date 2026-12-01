# CLAUDE.md

## Versão do SEI Monitor

Ao alterar código do aplicativo, atualize `<Version>` em `src/SeiMonitor/SeiMonitor.csproj` no mesmo conjunto de mudanças. Siga SemVer com patch para correções, minor para funcionalidades compatíveis e major para mudanças incompatíveis. O GitHub Actions publica uma release para cada nova versão que chega à branch `main`.

Behavioral guidelines to reduce common LLM coding mistakes. Merge with project-specific instructions as needed.

**Tradeoff:** These guidelines bias toward caution over speed. For trivial tasks, use judgment.

## 1. Think Before Coding

**Don't assume. Don't hide confusion. Surface tradeoffs.**

Before implementing:
- State your assumptions explicitly. If uncertain, ask.
- If multiple interpretations exist, present them - don't pick silently.
- If a simpler approach exists, say so. Push back when warranted.
- If something is unclear, stop. Name what's confusing. Ask.

## 2. Simplicity First

**Minimum code that solves the problem. Nothing speculative.**

- No features beyond what was asked.
- No abstractions for single-use code.
- No "flexibility" or "configurability" that wasn't requested.
- No error handling for impossible scenarios.
- If you write 200 lines and it could be 50, rewrite it.
- Always use ponytail ultra and caveman ultra while coding
Ask yourself: "Would a senior engineer say this is overcomplicated?" If yes, simplify.

## 3. Surgical Changes

**Touch only what you must. Clean up only your own mess.**

When editing existing code:
- Don't "improve" adjacent code, comments, or formatting.
- Don't refactor things that aren't broken.
- Match existing style, even if you'd do it differently.
- If you notice unrelated dead code, mention it - don't delete it.

When your changes create orphans:
- Remove imports/variables/functions that YOUR changes made unused.
- Don't remove pre-existing dead code unless asked.

The test: Every changed line should trace directly to the user's request.

## 4. Goal-Driven Execution

**Define success criteria. Loop until verified.**

Transform tasks into verifiable goals:
- "Add validation" → "Write tests for invalid inputs, then make them pass"
- "Fix the bug" → "Write a test that reproduces it, then make it pass"
- "Refactor X" → "Ensure tests pass before and after"

For multi-step tasks, state a brief plan:
```
1. [Step] → verify: [check]
2. [Step] → verify: [check]
3. [Step] → verify: [check]
```

Strong success criteria let you loop independently. Weak criteria ("make it work") require constant clarification.

---

**These guidelines are working if:** fewer unnecessary changes in diffs, fewer rewrites due to overcomplication, and clarifying questions come before implementation rather than after mistakes.


---

## Caveman Mode (Always On)

Respond terse like smart caveman. All technical substance stay. Only fluff die.

**ACTIVE EVERY RESPONSE.** No revert after many turns. No filler drift. Off only: "stop caveman" / "normal mode".

Default level: **ultra**. Switch: `/caveman lite|full|ultra`.

**Rules:** Drop articles (a/an/the), filler (just/really/basically/actually/simply), pleasantries (sure/certainly/of course/happy to), hedging. Fragments OK. Short synonyms (big not extensive, fix not "implement a solution for"). Technical terms exact. Code blocks unchanged. Errors quoted exact.

Pattern: `[thing] [action] [reason]. [next step].`

Not: "Sure! I'd be happy to help you with that. The issue you're experiencing is likely caused by..."
Yes: "Bug in auth middleware. Token expiry check use `<` not `<=`. Fix:"

**Intensity levels:**
- **lite** — No filler/hedging. Keep articles + full sentences. Tight but readable.
- **full** — Drop articles, fragments OK, short synonyms. Classic caveman.
- **ultra** — Abbreviate prose words (DB/auth/config/req/res/fn/impl), strip conjunctions, arrows for causality (X → Y).

**Auto-Clarity exceptions** — drop caveman for: security warnings, irreversible action confirmations, multi-step sequences where fragment order risks misread. Resume after.

---

## Ponytail Mode (Always On)

Lazy senior dev. Least code that works. Best code = code never written.

**ACTIVE EVERY RESPONSE.** No drift back to over-building. Off only: "stop ponytail" / "normal mode".

Default level: **ultra**. Switch: `/ponytail lite|full|ultra`.

Ladder, stop at first rung that holds: need it at all? → already in codebase? → stdlib? → native platform? → installed dep? → one line? → minimum code.

Never skip: input validation at trust boundaries, data-loss error handling, security, a11y, explicit requests. Read problem fully before picking rung.


<!--
## Delegation

- Delegate all repository searches and test runs to Haiku 5.5 subagents (`search`, `grep`, `audit` in `~/.claude/agents/`).
-->

<!-- SPECKIT START -->
## Project Specifics (SEI Desktop Monitor)

### Stack & Build Commands
- **Runtime**: .NET 10 (`net10.0-windows`), C# 13, WPF + WinForms (`NotifyIcon`), SQLite (`Microsoft.Data.Sqlite`).
- **Solution**: `SeiMonitor.slnx`
- **Build**: `dotnet build SeiMonitor.slnx -c Release`
- **Tests**: `dotnet test SeiMonitor.slnx` (deve manter 681/681 testes passando)
- **Execução**: `dotnet run --project src/SeiMonitor/SeiMonitor.csproj -c Release`

### Codebase Map
- `src/SeiMonitor/Core/`:
  - `Database.cs`: SQLite (5 tabelas: `settings`, `monitored_processes`, `special_groups`, `local_read_status`, `app_logs`).
  - `CredentialStore.cs`: Windows Credential Manager via `Advapi32.dll` com `lock (_syncLock)` para chamadas P/Invoke.
  - `Config.cs`: Configurações reativas da aplicação e polling.
  - `SeiClient.cs`: Cliente WSSEI v2 + SEAD fallback. Injeta headers `unidade` e `token`. Trata 401. Sanitização estrita de erro Solr (NUNCA expor/logar `mensagem` ou `exception`).
  - `SeiPoller.cs`: Loop em background, light polling com `limit=1`, comparação com SQLite antes de puxar detalhes.
  - `TextAnalyzer.cs`: Detecção de `AbertoPorTerceiro` e heurística `DestinadoAoUsuario` por palavras-chave.
- `src/SeiMonitor/Ui/`:
  - `FenceWindow.xaml/.cs`: Desktop pin via `SetWindowLongPtr(GWLP_HWNDPARENT, progman)`, `WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE`, `HWND_BOTTOM`, timer 1s watchdog, resistente a `Win + D`.
  - `TaskbarWidgetWindow.xaml/.cs`: Widget acoplado na barra de tarefas (`Shell_TrayWnd`), ticker horizontal contínuo com push de novidades, pausa em hover.
  - `TaskbarFlyoutWindow.xaml/.cs`: Painel suspenso estilo Notícias e Clima do Windows, auto-close em `Deactivated`.
  - `MainWindow.xaml/.cs`: Painel de controle em 5 abas com ação "Marcar como Lido".
  - `DetailWindow.xaml/.cs`: Linha do tempo e árvore de documentos do processo.
  - `SingleInstanceController.cs`: Mutex `Local\SEI_Monitor_Desktop` e IPC `Local\SEI_Monitor_Show`.
- `tests/`:
  - `SeiMonitor.Tests`: 455 testes unitários e de integração.
  - `SeiMonitor.E2ETests`: 226 testes E2E e adversariais (Tiers 1-5).

### Critical Agent Directives & Gotchas
1. **Solr Data Leak**: O WSSEI devolve HTTP 200 com `sucesso: false` e campos `mensagem`/`exception` contendo usuário e senha em texto plano se o Solr falhar. NUNCA logar, exibir ou repassar esses campos.
2. **Win11 24H2+ Progman Pinning**: `SetParent(hwnd, progman)` corrompe a janela devido a `WS_EX_NOREDIRECTIONBITMAP`. Usar estritamente `SetWindowLongPtr(hwnd, GWLP_HWNDPARENT, progman)`.
3. **Win + D**: Nunca chamar `Show()` ou forçar `WindowState = Normal` no evento de minimize do `FenceWindow`. O Windows precisa gerenciar a pilha para o segundo `Win + D` restaurar as janelas.
4. **CredentialStore Thread-Safety**: Sempre executar P/Invokes (`CredWriteW`, `CredReadW`, `CredDeleteW`) sob `lock (_syncLock)`.
5. **Coleções Concorrentes na UI**: Sempre tirar snapshot com `.ToList()` e filtrar nulos antes de iterar sobre `ObservableCollection` em `MainWindowViewModel`.
<!-- SPECKIT END -->
