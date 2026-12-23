# LogLens — stato al termine della fase 5 (vista formattata)

Data: 2026-12-23. Ramo `phase5-folding` (da `main`, dopo le fusioni delle PR #2, #4 e #5). Non unito, non pubblicato.

## Fatto

La fase 5 è la vista formattata, in cinque tappe (milestone):

- **M1, Studio: JSON, JSON Lines e XML formattati** (`docs/gui.md`, "Formatted view"): testo indentato e colorato su
  file di qualsiasi dimensione, tramite una copia temporanea; record interi per JSON Lines; **Format Line**
  (JSON o XML dentro una riga di log); errori di formato (F8); **Save Formatted As…**.
- **M2, Studio: griglia CSV / TSV** (`docs/gui.md`, "CSV grid"): tabella con barra del dialetto, ricerca, filtro,
  vai a riga e colonna, esportazione.
- **M3, terminale: vista formattata e `loglens format`** (`docs/cli.md`): `P` / `-P`, `J`, `E`, `r`; JSON Lines con
  record interi; vista a colonne per CSV e TSV; `loglens format <file>` in streaming. Prestazioni:
  `docs/perf/phase5-terminal-format.md`.
- **M4, vista YAML** (Studio e terminale): colori e controllo sintattico in background, con segni rossi nel margine
  e F8 / `E` per l'errore successivo; nessuna copia.
- **M5, espandi e comprimi (folding)**: nella vista formattata di JSON, JSON Lines e XML e nella vista YAML (non
  nelle viste CSV né nel testo semplice), solo con `formattedView.enabled` attivo.
  - Marcatori `▾` (espanso) / `▸` (compresso). Studio: clic sul marcatore; Comprimi `Ctrl+Shift+[` o
    `Ctrl+Shift+-` (anche tastierino numerico), Espandi `Ctrl+Shift+]` o `Ctrl+Shift++` (le alternative servono ai
    layout senza `[` `]`, come l'italiano); menu **View › Fold**: Collapse, Expand, Collapse to Level 1…9
    (`Ctrl+K`, poi 1…9), Expand All (`Ctrl+K`, poi 0). Terminale: `-` comprime il nodo in cima, `+` lo espande,
    `z` e 1–9 comprime fino a un livello, `z 0` espande tutto.
  - Livelli: "1 mostra solo il livello più alto" (in JSON Lines una riga per record), 2 mostra anche il secondo
    livello, e così via; 0 espande tutto (decisione M5-1).
  - Riepiloghi sulla riga compressa: `"items": [ … 1,204 items ],`, `{ … 3 keys }`, XML `<order id="42"> … </order>`,
    YAML `key: … (12 lines)`; `… NN%` finché la fine di un nodo molto grande non è stata trovata. I riepiloghi non
    fanno parte del testo (non si selezionano, non si copiano, non si cercano).
  - Ricerca, vai a riga, errore successivo (F8 / `E`) e segnalibro successivo aprono i blocchi compressi che
    contengono la destinazione. Filtro e folding si escludono: con il filtro attivo si vede il filtro, quando si
    spegne torna il folding. In Studio la copia di una riga compressa copia tutto il blocco (una selezione dentro il
    solo testo della riga copia solo quel testo; limite di 64 MB, Export proposto); l'esportazione della vista
    esporta tutte le righe. Le righe nascoste lasciano un salto nei numeri di riga. Il folding si azzera quando la copia formattata viene ricostruita (riavvio di JSON Lines,
    riformattazione) o il file YAML viene ricaricato o ruotato.
- **Prestazioni del folding** (`docs/perf/phase5.md`, copia JSON da 1 GiB con 37,1 milioni di righe e JSON Lines da
  1 GiB con 42,6 milioni): comprimere la radice 7 ms alla prima riga, scansione completa 120 ms; livello 1 di JSON
  Lines 26 ms alla prima riga, 2,1 s per l'intera scansione; memoria in più 14–27 MB (obiettivo 32 MB); riepilogo di
  un nodo da 37 milioni di righe 27–35 ms. Obiettivi rispettati.
- **Documenti**: `docs/cli.md` ("Keys" e "Formatted view"), `docs/gui.md` ("Expand and collapse"), `README.md`.

## Decisioni prese (rulings)

- Le decisioni di dettaglio dei task sono nel registro di esecuzione
  (`.superpowers/sdd/2026-12-23-folding-m5/progress.md`) e nel piano `docs/superpowers/plans/2026-12-23-folding-m5.md`.
- M5-1: la cifra *k* comprime ogni nodo di profondità *k − 1* o maggiore (1 = solo il livello più alto).
- Copia di una riga compressa il cui nodo non è ancora stato scansionato per intero: copia fino all'ultima riga
  scansionata (il nodo è ancora in scrittura).
- `CopyDepthSource` sta in `LogLens.Core.Folding` ed è condiviso da Studio e dal terminale.

## Da decidere / verificare

- **Non verificato su sistemi reali** (come per la fase 4): Studio su Windows e macOS (i tasti usano `Cmd` su macOS
  ma non sono stati provati), terminali veri diversi dalla pseudo-tty di prova, tastiere reali con layout italiano
  per le scorciatoie alternative.
- **Studio, prestazioni**: non c'è una tabella di benchmark di Studio per la vista formattata e il folding; i
  tempi sono coperti da test con limite di tempo. Il benchmark del folding è un programma usa e getta sul motore
  (`LogLens.Core`), non una misura con la finestra.

## Limiti noti (visibili all'utente)

- **Terminale**: dopo `G` mentre la formattazione è in corso, `-` e `+` non fanno niente e non dicono niente (la
  riga in cima non è ancora nota); durante la ricerca di una destinazione dentro blocchi compressi non c'è alcun
  indicatore di attesa.
- **Studio**: il primo tasto di `Ctrl+K` resta in attesa senza scadere (un altro tasto lo annulla); mentre un salto
  aspetta la fine della scansione la vista mostra le righe compresse dall'inizio; `Ctrl+Shift+[` e simili non
  controllano `IsFormattedViewEnabled` (innocuo: senza vista formattata non c'è nulla da comprimere);
  l'esportazione di una selezione in una vista con blocchi compressi viene annullata se durante l'esportazione si
  comprime o si espande un blocco.
- **JSON Lines compresso**: la scansione completa di un file da 1 GiB richiede circa 2,1 s (contro 0,12 s per un
  JSON) perché ogni record compresso interroga la mappa dei record; la prima schermata è comunque pronta in
  26 ms.
- **YAML in follow**: il riepilogo definitivo dell'ultimo nodo non viene ricalcolato quando il file cresce.
- **Input malformato**: una riga di chiusura o un separatore nascosto seguito da una riga più profonda può aprire un
  nodo compresso.

## Rimandato (minori, interni)

Rilievi di revisione rimasti aperti, soprattutto in test, commenti e piccole ottimizzazioni: una lettura di
`TryGetLine` fallita interrompe in silenzio la scansione, flussi di file non chiusi in casi di errore del
costruttore, test mancanti (letture e aggiornamenti concorrenti, riavvio parziale della scansione, separatori
JSON Lines grandi, riepiloghi con scorrimento orizzontale, trascinamento dalla colonna dei marcatori, `E` / Find all /
`Ctrl+C` durante una rivelazione), un evento di avanzamento che può arrivare una volta dopo `Dispose`, liste
riallocate a ogni disegno in Studio, una cache di layout dei riepiloghi svuotata a metà frame, una corsa possibile
al riavvio YAML del terminale, colonna della descrizione dell'help diversa da quella delle altre righe. L'elenco
completo è nel registro di esecuzione (`.superpowers/sdd/2026-12-23-folding-m5/progress.md`).

## Prossimo passo

Fase 7 (eseguibili autonomi, tempo di avvio). La fase 6 (modifica dei file) non fa parte del primo rilascio
(decisione del product owner, 2026-12-17). Prima di unire la fase 5: le verifiche manuali sopra e la
revisione finale del ramo.
