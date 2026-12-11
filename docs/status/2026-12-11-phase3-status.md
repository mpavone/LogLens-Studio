# LogLens Studio — stato al termine della fase 3 (GUI in sola lettura)

Data: 2026-12-11. Ramo `phase3-gui` (da `phase2-cli`). Non unito, non pubblicato. Repository:
https://github.com/mpavone/LogLens-Studio (vuoto finora).

## Fatto

- **LogLens Studio** (src/LogLens.Gui, Avalonia 12): tab, controllo di testo proprio con Unicode completo
  (shaping, bidi, caratteri larghi), vai a riga, trova / trova successivo, Find All, vista filtrata,
  segnalibri, follow, scelta del lock (`Detached` / `None`), copia ed export della selezione, impostazioni
  persistenti, file recenti, icona. Guida utente: `docs/gui.md`.
- **Menu contestuale e menu Edit**: Copy, Select All, Find / Find All sul testo selezionato, Export Selection,
  Toggle Bookmark.
- **Open Folder**: barra laterale con l'elenco dei file di una cartella; un clic apre il file.
- **Find in Files**: cartella, pattern dei file (`*.log;*.txt`), sottocartelle, testo o regex, maiuscole,
  parola intera; risultati raggruppati per file, un clic apre il file sulla corrispondenza. Elenco
  interrompibile, link simbolici a cartelle non seguiti, file speciali e binari saltati, al massimo
  100.000 righe.
- **Test**: Core 289 ok / 1 saltato; CLI 156 ok / 3 saltati (solo Windows); GUI 394 ok.
- **Prestazioni**: `docs/perf/phase3.md` (1–10 GiB) e `docs/perf/50gib.md` (50 GiB, 467.282.698 righe:
  prima schermata 9,1 ms, indicizzazione 37,9 s, 680 MB di memoria). Sintesi nel `README.md`.

## Decisioni prese (rulings)

- Le decisioni di dettaglio dei task sono nel registro di esecuzione e nelle specifiche
  `docs/superpowers/specs/2026-12-11-*.md` (marcate **[call]**).
- Cache delle righe con un budget di 8.388.608 caratteri oltre alle 4096 righe (spec §11).
- Find in Files: un timeout della regex salta solo quel file; anteprima di 200 caratteri per riga.

## Da decidere / verificare

- Target dei 16 ms (`docs/perf/phase3.md`): rispettato misurando il disegno della vista (≈ 4 ms salto,
  ≈ 1,5 ms scroll), non misurando la finestra headless completa (≈ 25 ms, quasi tutto rendering software
  di test). Latenza su desktop reale non misurata.
- Verifiche manuali (`docs/gui.md`): dialoghi nativi, drag and drop, scorciatoie Cmd su macOS, tema e font.
- Windows e macOS mai eseguiti.

## Rimandato (minori)

- Vista filtrata fotografica (in follow non aggiunge righe nuove); segnalibri non salvati alla chiusura;
  link simbolici aperti in due tab; trova successivo senza percentuale; caratteri C1 invisibili.
- Menu contestuale: Ctrl invece di Cmd su macOS; Select All non azzera la colonna del cursore; voci Edit
  attive senza tab; Edit › Copy agisce sul log anche con il fuoco nella casella di ricerca.
- Barra laterale: ordinamento diverso tra Folder e Find in Files; nessuna larghezza massima.
- Indicizzazione da disco a 1,4 GB/s contro 3,9 GB/s della ricerca; `search` della CLI più lenta di Find All
  (probabile doppia lettura).

## Prossimo passo

Fase 4 (viewer da terminale, TUI) o fase 5 (profili di formato ed evidenziazione), secondo la specifica §15.
