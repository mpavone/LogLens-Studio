# LogLens — stato al termine della fase 4 (viewer da terminale)

Data: 2026-12-16. Ramo `phase4-tui` (da `phase3-gui`). Non unito, non pubblicato.

## Fatto

- **Viewer da terminale** (`src/LogLens.Cli/Tui`, Terminal.Gui 2.6.0): `loglens view <file>` e `loglens <file>`
  su un terminale, sul modello di `less`. Scorrimento per riga, pagina e mezza pagina, scorrimento laterale,
  vai a riga, ricerca avanti e indietro (letterale o regex, maiuscole, parola intera, smart case),
  successivo / precedente, vista filtrata (`&`), elenco Find all (`L`), follow (`F`), numeri di riga
  (`-N`, `#`), rotella del mouse, help. Opzioni `-N`, `--lock`, `--encoding`. In una pipe, o con
  `LOGLENS_NO_TUI=1`, `view` stampa il file come prima. Guida utente: `docs/cli.md`.
- **`G` / `F` su un file ancora in indicizzazione** mostrano subito le vere ultime righe (righe lette da
  offset in byte); risalire da lì non richiede l'indice.
- **Filtro attivo in follow**: le nuove righe corrispondenti si aggiungono man mano che il file cresce;
  troncamento o rotazione rieseguono il filtro.
- **Condiviso con Studio**: le sorgenti di righe, la cache delle righe visibili e l'accumulo di Find all sono
  passati in `LogLens.Core.Viewing` (il comportamento di Studio non cambia; i suoi test passano ancora).
- **Gestione del terminale**: ripristinato con `q`, SIGTERM, SIGHUP ed eccezioni non gestite; Ctrl+C ferma
  una ricerca e non esce mai; uscita 0, 2 in caso di errore.
- **Test**: 949 nella soluzione, 945 ok, 4 saltati, 0 falliti.
- **Prestazioni**: `docs/perf/phase4.md`. Headless, su 1 e 10 GiB: prima schermata 4,9 / 5,4 ms in media
  dopo l'apertura, `G` durante l'indicizzazione 3,7 / 2,9 ms, salto a una riga casuale 2,5 ms, con indice
  incompleto dove conta (registrato nel benchmark). Avvio del processo `loglens view` pubblicato (file
  singolo) sotto uno pseudo-terminale: circa 0,33 s fino alla prima riga di log, 0,44 s fino all'uscita
  dopo `q`.
- **Benchmark**: `-- tui [--sizes 1,10] [--startup <loglens>]` in `benchmarks/LogLens.Benchmarks`.
- **Pubblicazione**: `dotnet publish src/LogLens.Cli -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true`
  produce un `loglens` da 83 MB (copiato in `publish/`, ignorata da git).

## Decisioni prese (rulings)

- Le decisioni di dettaglio dei task sono nel registro di esecuzione e nelle specifiche
  `docs/superpowers/specs/2026-12-11-tui-viewer-design.md` (marcate **[call]**).
- Finestra iniziale della scansione all'indietro per la modalità fine file: 4 KiB (il piano diceva 64 KiB;
  64 KiB ha misurato circa 540 ms per 1.000 passi).
- `System.Text.Json` fissato a 11.0.1 in `LogLens.Cli` (Terminal.Gui 2.6.0 porta la 11.0.0, con un advisory,
  e la build tratta gli avvisi come errori).
- Questo file è datato 2026-12-16, il giorno in cui è stato scritto (il piano indicava 2026-12-11).

## Da decidere / verificare

- **Avvio**: la prima schermata è disegnata entro 200 ms dall'apertura con ampio margine (5 ms), ma il
  processo impiega circa 0,33 s per mostrarla. Una scomposizione fatta a mano, una tantum (non prodotta dal
  benchmark nel repository): circa 190 ms prima che Terminal.Gui arrivi allo schermo alternativo. Native AOT
  / ReadyToRun restano nella fase 7.
- **Non verificato su sistemi reali**: sessione SSH vera, PuTTY, Windows Terminal, Terminal di macOS,
  terminali a 16 colori, ridimensionamento in un terminale vero, selezione con Shift+trascinamento. L'elenco
  è in `docs/cli.md` ("Manual checks"). Windows e macOS non sono mai stati eseguiti.
- `LongLine_WithAOneCharSearch_StillDrawsFast` (limite di tempo reale sul disegno) è fallito circa una volta
  su 25 sotto carico; va reso robusto prima dell'unione.

## Limiti noti (visibili all'utente)

- Su un terminale stretto la riga di stato è tagliata a destra: `FOLLOW`, il filtro o un avviso possono
  restare nascosti dietro un nome di file lungo.
- La schermata di help non è paginata: con meno di 20 righe la fine è tagliata. La riga di Ctrl+C dice solo
  "stop a search".
- Una riga più lunga dei 64 KiB letti dal viewer è tagliata senza alcun segno.
- Le corrispondenze sono sottolineate sul testo visualizzato, quindi una regex su caratteri di controllo non
  è sottolineata.
- Annullare la prima esecuzione di un filtro porta la vista alla prima corrispondenza; un filtro preso dalla
  modalità fine file, quando si esce, torna alla riga 1.
- Dopo una rotazione o un ricaricamento in follow in modalità fine file, la vista non torna da sola alla fine.
- Un annullamento (`OperationCanceledException`) che sfugge al viewer esce con 130 in silenzio invece di 2.
- La vista filtrata di Studio chiama il motore di ricerca una volta per ogni corrispondenza nascosta (lo
  stesso schema che aveva il viewer prima della correzione); Studio non è stato modificato in questa fase.

## Rimandato (minori, interni)

Rilievi di revisione rimasti aperti, soprattutto in test e commenti: un passaggio di ricerca live fallito
aspetta la crescita successiva; una riga finale senza newline può lasciare una corrispondenza regex parziale;
test mancanti sui casi limite (finestre UTF-16, CRLF a cavallo di una finestra, ricerca dalla modalità fine
file, sostituzione della sorgente con l'elenco aperto); helper di test duplicati; un controllo da 200 ms di
tempo reale in un test di Core che può essere instabile su una macchina carica. L'elenco completo è nel
registro di esecuzione (`.superpowers/sdd/2026-12-11-tui-viewer/progress.md`).

## Prossimo passo

Fase 5 (profili di formato ed evidenziazione) o fase 7 (eseguibili autonomi, tempo di avvio), secondo la
specifica §15. Prima di unire la fase 4: le verifiche manuali sopra e il test instabile.
