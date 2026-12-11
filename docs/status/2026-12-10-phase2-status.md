# LogLens — stato al termine della fase 2 (CLI)

> Project renamed from MLogPad to LogLens (product owner decision, 2026-12-11).

Data: 2026-12-10. Ramo `phase2-cli` (da `phase1-core` b946c9d). Non unito, non pubblicato.

## Fatto

- Comando `loglens` (src/LogLens.Cli): `lines`, `view` / `loglens <file>`, `head`, `tail [-f]`,
  `search <pattern> [file...]` (ordine come grep, confermato), `stats`; opzioni globali `--lock`, `--encoding`;
  codici di uscita 0/1/2/130. Guida utente: `docs/cli.md`. Prestazioni: `docs/perf/phase2.md`.
- Motore (Core): `TryGetLine`, validazione opzioni, errori distinti (file mancante, permesso, cartella, lock),
  rifiuto codifiche non supportate, `TextMatcher`, `Generation` + `BeforeFollowSwitch` (tail -f senza perdita
  di righe alla rotazione), `LfCount`/`CrLfCount`/`LongestLine`, `LineStreamer` (lettura a blocchi da 1 MiB).
- Test: Core 248 ok / 3 saltati; CLI 155 ok / 3 saltati (solo Windows).
- Prestazioni (1 GiB, cache calda): `lines` 1,61 GB/s; `search` letterale 4,08 GB/s; regex 1,30 GB/s;
  `head` su 5 GiB < 1 ms in-process (~70–80 ms processo intero).

## Decisioni prese (rulings)

- R1 `search` con ordine grep — confermato dall'utente.
- R2 i nomi dei sottocomandi hanno precedenza su un file con lo stesso nome.
- R3 test di tempo di `head` su file da 200 MB (il benchmark copre 5 GiB).
- R4 `tail -f` su troncamento: avviso su stderr e ristampa dall'inizio (come GNU tail; possibili duplicati).
- R5 `LfCount` conta tutti i LF compresi quelli dei CRLF.
- R6 pipe chiusa → uscita silenziosa con codice normale; altri errori di scrittura (disco pieno) → codice 2.
- Core modificato per la rotazione in `tail -f` (hook `BeforeFollowSwitch`, `Generation`).
- Stdout diretto (fd 1) solo per pipe; per file si usa lo stream della console (offset condiviso).

## Da verificare

- Windows e macOS mai eseguiti: stdout su pipe, codici d'errore pipe, code page console, glob con `\`.

## Rimandato (minori, da valutare nelle prossime fasi)

- Prima della fase 3 (GUI): tipi di eccezione di `ChangeLockMode` (file sparito / permesso → oggi FileLockException);
  finestra swap→publish di `Generation` (documentata: i consumatori devono ricontrollare `Generation`).
- `tail -f`: duplicati con troncamenti ravvicinati; avviso "file truncated" anche per riscritture e rotazioni in
  Detached; in Detached la crescita subito prima della rotazione può andare persa (documentato); SIGTERM esce con
  143 senza svuotare l'output; riga parziale iniziale mostrata dopo 2 intervalli.
- `lines`: se il file si accorcia durante la lettura, output parziale con codice 0; righe enormi usano ~4,5× la
  loro dimensione in memoria.
- `stats`: "MB" sono MiB; letture separate dei contatori su documento vivo (TUI).
- `loglens frobnicate x` suggerisce `view --help`; fd 1 chiuso (`>&-`) dà "Permission denied" fuorviante.
- Pulizie di codice: duplicazione GetLine/TryGetLine, lista eccezioni in `CliApp.Report`, `IsMatch` senza uscita
  anticipata, glob che includono file nascosti.
- Copertura test: vari casi limite (più intervalli in `lines`, UTF-16 righe lunghe, DBCS, `-m`/`-C` negativi,
  timeout regex in `TextMatcher`, concorrenza).

## Prossimo passo

Fase 3: GUI in sola lettura (Avalonia), secondo la specifica §15.
