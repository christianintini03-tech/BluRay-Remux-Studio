# Coda di conversione: istruzioni, risultati e limiti

La scheda **Coda di conversione** elabora da sola molte sorgenti, una alla volta, senza finestre da confermare durante il lavoro. Usa il motore e i profili già presenti nel programma: non aggiunge programmi esterni e non cambia il modo in cui i file vengono convertiti.

> **Build di sviluppo locale.** Include la correzione EOS/PES per HEVC, integrata il 24/12/2026. Questa combinazione di coda e correzione è stata provata **solo con dischi sintetici**: prima di distribuirla o di elaborare una raccolta, prova un disco reale.

## Uso rapido

1. Apri `BluRayRemuxStudio.exe` e scegli la scheda **Coda di conversione**.
2. Imposta **Destinazione** e **Profilo**. Archivio è quello predefinito.
3. Premi **Aggiungi cartelle...** o **Aggiungi file...** (puoi sceglierne molti insieme), oppure trascinali nella lista. Con "Cerca anche nelle sottocartelle" puoi indicare un'intera raccolta.
4. Le righe vengono analizzate subito. Nessuna conversione parte finché non premi **Avvia / riprendi coda**.
5. Per le righe "Da decidere" fai doppio clic e scegli la playlist, il nome, le tracce o le esclusioni.

**Applica alle righe selezionate** assegna destinazione, profilo e opzioni a più righe insieme.

## Stati

| Stato | Significato |
| --- | --- |
| In attesa | Verrà elaborata. Qui tornano anche i job annullati o interrotti. |
| Analisi / Conversione / Verifica | In lavorazione. La percentuale è quella del motore. |
| Completo | Il file è stato riletto e verificato. File, report JSON e report TXT ci sono e la dimensione coincide. |
| Non verificato | Dolby Vision ricavato, salvato solo in `NON VERIFICATI` con il report accanto. Oppure un file video interrotto a lavoro finito, il cui report non ha un'impronta da ricontrollare. |
| Errore | Il motivo è nella riga, nel log e nel report. La coda passa al job successivo. |
| Da decidere | Serve una tua scelta. La coda salta la riga e prosegue. |
| Da preparare | Immagine ISO: vedi sotto. |

"Completo" non certifica il Dolby Vision e non garantisce la riproduzione su un apparecchio.

## Come viene scelto il film

Il programma propone una playlist solo in due casi:

- c'è **un solo** titolo più lungo della soglia degli extra (20 minuti, salvo diversa impostazione);
- i titoli lunghi sono più di uno, ma **identici** per clip, punti di ingresso e uscita, durata, capitoli e tracce.

In ogni altro caso la riga diventa "Da decidere", anche se una playlist del disco non è leggibile. Molti dischi con versioni diverse del film o playlist di disturbo finiranno qui: è voluto. Se il contenuto della playlist cambia dopo la scelta, il programma chiede di scegliere di nuovo.

## Profili e tracce

- **Archivio** conserva video, tracce audio e sottotitoli supportati senza ricodifica, con HDR10, HDR10+ e Dolby Vision se presenti. Le conserva tutte: qui non si escludono tracce. Su un file video corrisponde alla copia senza perdita in MKV.
- **Compatibilità Jellyfin** (solo dischi) permette di scegliere audio e sottotitoli. Senza modifiche vale la proposta del profilo.
- **Copia MKV**, **Copia MP4** e **MP4 compatibile** valgono per i file video. MP4 compatibile è l'unico che ricodifica. Se qualcosa non può essere trasferito, il job aspetta la tua conferma.
- **AC-3 italiano aggiuntivo** si aggiunge alle tracce originali. Se la sorgente non lo permette, il job prosegue senza e lo dichiara nei dettagli.
- **Dolby Vision ricavato** va solo in `NON VERIFICATI`. Togliendo la spunta, quei dischi restano "Da decidere".

## Pausa, annullamento, chiusura e crash

- **Pausa dopo il job corrente** finisce il job in corso e si ferma.
- **Annulla** interrompe subito, rimuove il file parziale e rimette il job in attesa. Il job ricomincia da capo: non riprende da metà file.
- La coda è salvata a ogni cambio di stato in `coda.json`, accanto alle impostazioni, con una copia `.bak`. Un file danneggiato viene conservato con un altro nome e si riparte dalla copia.
- Dopo un crash nessun job è dato per riuscito sulla parola. Se il report e il file ci sono, il file di un disco viene riletto per intero e confrontato con l'impronta SHA-256. Se mancano, il job si rifà.
- Dopo tre interruzioni dello stesso job la riga diventa "Errore".
- Un crash può lasciare una cartella `.brs-tmp-...` nella destinazione. **Pulisci temporanei** elenca e rimuove solo quelle nate durante i job della coda, dopo conferma.
- `BluRayRemuxStudio.exe --riprendi-coda` apre la finestra e riparte da solo. Non viene creato alcun avvio automatico in Windows.

La coda si può aprire in una sola finestra per volta: una seconda copia del programma la mostra in sola lettura.

## Spazio, duplicati e sovrascritture

- Prima di ogni job lo spazio libero deve coprire la dimensione stimata più la **riserva** (5 GB, modificabile). Vale anche per i percorsi di rete UNC. Se non basta, o se non si riesce a leggere, **tutta la coda si ferma** e il job resta in attesa.
- Se il disco si riempie durante la scrittura, il job va in errore, il file parziale viene rimosso e i job successivi non partono.
- Se il file di uscita esiste già, la riga diventa "Da decidere": niente sovrascritture e nessuna seconda copia dello stesso film. Il suffisso " (2)" compare solo se due sorgenti **diverse** in coda avrebbero lo stesso nome automatico nella stessa destinazione.
- La stessa sorgente non si aggiunge due volte con lo stesso profilo e la stessa playlist.
- Gli originali non vengono mai modificati o cancellati. **Togli righe** non cancella file.

## Portare la coda sulla macchina virtuale

**Esporta coda...** salva i job non conclusi in JSON (completo) o TXT. **Importa coda...** controlla tutto il file: se una voce non è valida, non importa nulla e indica quale. I percorsi devono esistere anche sull'altro PC: conviene usare percorsi di rete, ad esempio `\\nas\film\Titolo`. Le playlist scelte a mano viaggiano con la coda; quelle proposte vengono ridimostrate dall'analisi.

Il TXT ha una riga per sorgente, e solo il primo campo è obbligatorio:

```text
# sorgente | destinazione | nome | profilo | playlist | opzioni
\\nas\film\Titolo A
\\nas\film\Titolo B | \\nas\uscita | Titolo B (2026) | archivio | 00800.mpls | ac3
D:\video\clip.mkv | D:\uscita | | copia-mp4
```

Profili: `archivio`, `jellyfin`, `copia-mkv`, `copia-mp4`, `mp4-compatibile`. Opzioni, separate da virgola: `ac3`, `no-non-verificato`, `tracce=chiave+chiave`, `audio=chiave`. Le esclusioni confermate viaggiano solo nel JSON.

## Log e report

Nella cartella dei report ogni job ha un log `coda-...log.txt` e il report del motore. Alla fine di ogni esecuzione viene scritto `riepilogo-coda-...txt`.

## Limiti

- **ISO**: il programma non le legge. Apri l'immagine in Windows e aggiungi l'unità creata, oppure copia la cartella `BDMV` già leggibile.
- **Sorgenti cifrate**: vengono segnalate come errore, non lette né sbloccate.
- **DVD-Video** e strutture BDMV incomplete vengono saltati con un avviso.
- Lo spazio è controllato prima di partire. Se altri programmi scrivono sullo stesso disco, può finire durante il lavoro.
- L'eseguibile non è firmato: non disattivare le protezioni di Windows.

## Collaudo del 24/12/2026

Windows 11 Pro x64, solo dischi e clip sintetici di pochi secondi. Nessun film, nessun NAS, nessuna pubblicazione.

| Prova | Esito |
| --- | --- |
| Suite prima delle modifiche | 98 superati, 0 falliti, 0 saltati |
| Suite completa con coda e correzione EOS/PES | 127 superati, 0 falliti, 0 saltati (98 originali + 7 HEVC della patch + 22 della coda) |
| Controllo dei test della coda: 10 difetti introdotti apposta in copie temporanee (prima della correzione EOS/PES) | 10 scoperti su 10 |
| Eseguibile pilotato dalla finestra: scelta di una cartella con 8 dischi, ricerca ricorsiva, analisi, avvio, chiusura | 5 completi, 1 non verificato, 2 errori previsti |

I 22 test della coda coprono: due riusciti, uno fallito e il successivo riuscito; eccezioni impreviste del motore; dischi HEVC con PES divisi, marcatore EOS incompleto o troncamento reale; playlist uniche, duplicate e ambigue; spazio insufficiente, ignoto e disco pieno in scrittura; duplicati; annullamento e ripresa; processo ucciso a metà scrittura; report o file mancanti, troncati o alterati; salvataggio interrotto e temporanei orfani; importazione ed esportazione; ISO e cifrati; Dolby Vision ricavato; tracce e AC-3; finestra ed eseguibile vero.

**Non provato:** sostituzione delle DLL FFmpeg con altre (il test esistente la salta se mancano), film reali e dischi di dimensione reale con questa build (nemmeno quelli che hanno motivato la correzione EOS/PES), NAS e macchina virtuale, Windows 10, caduta della rete durante il lavoro. Il percorso UNC è stato provato solo con la condivisione locale dello stesso PC.

SHA-256 di `BluRayRemuxStudio.exe` collaudato:
`879a7a5fa27bf682f0e1534dd2997c81e102025bf2985dfda2aaebccc1dd50dc`

Per rifare la suite in parti indipendenti, dalla cartella della build: `tests\BrsAutoTests.exe --parte 1/6` (poi 2/6 e così via).

## Correzione EOS/PES per HEVC

Alcuni dischi dividono i dati video HEVC in punti che le versioni precedenti non accettavano, e la conversione si fermava con "NAL troncato". Ora:

- un'unità video divisa tra più pacchetti PES viene ricomposta senza perdere byte, nello strato base e in quello Dolby Vision;
- se il film finisce con un marcatore di fine sequenza incompleto (il solo byte `0x48`), viene omesso **solo quel byte**. Vale unicamente alla fine reale dell'ultima clip, per video HEVC a strato singolo. Il report lo dichiara sia negli avvisi sia nella riga "Marcatore HEVC di fine sequenza";
- un vero troncamento resta un errore e non produce alcun file, come lo stesso marcatore incompleto tra una clip e la successiva;
- un estratto breve (strumento di diagnosi) da un disco con video diviso tra i PES viene rifiutato: serve il remux completo.

Origine: `BluRay-Remux-Studio-EOS-verified-20261221-LF.patch`, 35632 byte, SHA-256 `e2b148386677607f05fbab77a3febf08194afba9210894af7476e452f903b50a`. È stata applicata senza modifiche a `Codecs.cs`, `Digest.cs`, `Remux.cs`, `Ts.cs`, `Verify.cs` e `tests/Tests.cs`, in un commit separato. Il collaudo precedente della patch con materiale sul NAS è dichiarato da chi l'ha fornita e non è stato ripetuto qui.

La stessa prova dalla scheda della coda, con 8 dischi sintetici:

| Disco | Pacchetto precedente | Questo pacchetto |
| --- | --- | --- |
| Normale | Completo | Completo |
| PES divisi, Dolby Vision a due strati | Errore | Completo |
| PES divisi, Dolby Vision a strato singolo | Errore | Completo |
| PES diviso solo nella seconda clip | Errore | Completo |
| Marcatore EOS incompleto a fine film | Errore | Completo |
| PES divisi, Dolby Vision ricavato | Errore | Non verificato |
| Marcatore EOS incompleto tra due clip | Errore | Errore |
| Film davvero troncato | Errore | Errore |

## Se si modifica ancora il motore

La coda sta in `src/Queue.cs`, `src/QueueScan.cs`, `src/QueueRunner.cs` e `src/QueuePanel.cs`. Dipende da questi punti del motore; se cambiano, va aggiornato `QueueRunner.cs`:

- **Lavori**: analisi, conversione dei dischi e dei file passano da `IQueueEngine` (`Analyzer.Analyze`, `Jobs.Run`, `Conv.Probe/Plan/Run`).
- **Chiamate dirette**: `Jobs.NewRequest`, `HasDerivedDovi`, `DefaultOutputName`, `RemoveOwnTemp`, `UnverifiedFolder`, `DerivedBlock`; `Compat.Build/DefaultSelection`; `Ac3Option.Available/Kbps`; `Conv.TryPreset/DefaultName`; `CopyCheck.Run`; `Analyzer.Features`; `Sniff.ContainerName`; `Disk.FreeBytes`.
- **Testi riconosciuti**: le fasi che iniziano con "Rilettura", "Prova di decodifica", "Pubblicazione", "Copia separata" (solo per mostrare "Verifica"); i motivi "Spazio insufficiente", "Spazio libero della destinazione" e "Spazio su disco esaurito" (fermano la coda).
- **Report JSON**: nome che finisce con le prime 8 cifre di `JobId`; campi `JobId`, `Status`, `Published`, `FinalPath`, `UnverifiedCopy`, `OutputBytes`, `OutputSha256`, `Reasons`.

Dopo ogni modifica va rieseguita l'intera suite: i test della coda usano il motore vero e segnalano se uno di questi punti è cambiato.
