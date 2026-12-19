# Converti file video: istruzioni e risultati del collaudo

Questa copia aggiunge una seconda scheda, **Converti file video**, accanto alla sezione Blu-ray (BDMV), che resta invariata. La scheda converte un singolo file video **non cifrato** per TV, telefono e PC. Il contenitore viene riconosciuto dal **contenuto** del file, non dall'estensione.

Data del collaudo: 19/12/2026, Windows 11 Pro x64, solo clip sintetiche generate dai test. Non sono stati usati film, NAS, credenziali o installazioni, e non c'è stata alcuna pubblicazione.

## I tre preset

| Preset | Cosa fa | Ricodifica |
| --- | --- | --- |
| **Copia senza perdita → MKV** | Cambia solo il contenitore. Video, audio e sottotitoli vengono copiati byte per byte; capitoli con i nomi, lingue e metadati HDR restano. | No |
| **Copia senza perdita → MP4** | Cambia solo il contenitore e porta le tracce che l'MP4 accoglie: H.264, HEVC, AAC, AC-3, E-AC-3, MP3 e sottotitoli testo (diventano tx3g). Conserva la rotazione (matrice), HDR10 statico e la configurazione Dolby Vision 5/8/10. Il moov va in testa per l'avvio rapido. | No |
| **MP4 compatibile** | Video H.264 High 8 bit fino a 1080p (o 1080x1920 in verticale), audio AAC-LC stereo a 160 kb/s; sottotitoli testo e capitoli restano. Usa i componenti multimediali già presenti in Windows (Media Foundation); nessun componente viene scaricato, installato o distribuito. | Sì, ma solo con questo preset, ed è dichiarata nel piano |

Regole comuni a tutti i preset:

- **Nessuna perdita silenziosa.** Prima di scrivere, il piano elenca cosa viene trasferito, cosa viene modificato e cosa **non** viene trasferito: tracce non compatibili, PGS in MP4, titolo e tag globali, allegati, BlockAdditions. Se c'è qualcosa da escludere serve una conferma esplicita (finestra di domanda, oppure `--accetta-esclusioni`). Senza conferma non viene creato alcun file.
- **HDR.** Con "MP4 compatibile" i video HDR (PQ o HLG) e Dolby Vision vengono **bloccati**: il tone mapping HDR→SDR non è implementato e non viene mai fatto in silenzio. Il blocco scatta sia quando l'HDR è dichiarato nel contenitore sia quando lo è solo nel flusso (VUI dell'SPS HEVC), e anche quando HEVC o video a più di 8 bit non dichiarano il trasferimento. La copia senza perdita conserva l'HDR. Il Dolby Vision viene copiato così com'è, **senza alcuna certificazione Dolby Vision**.
- **Rotazione.** Nella copia in MP4 resta come matrice. Con "MP4 compatibile" Media Foundation raddrizza l'immagine, che viene salvata già in verticale e senza matrice; il collaudo ha verificato i pixel, quindi l'immagine non viene ruotata due volte. L'MKV non ha un campo di rotazione supportato dai lettori: un video ruotato da copiare in MKV viene bloccato e il programma suggerisce la copia in MP4.
- **Sicurezza del file.** La conversione scrive in una cartella temporanea `.brs-tmp-…` nella destinazione. Il file viene riletto e verificato (impronta SHA-256 di ogni campione, tempi, configurazioni, lingue, capitoli), poi decodificato di prova con Media Foundation. Solo dopo viene pubblicato in modo atomico. Un file esistente non viene mai sovrascritto: il nuovo prende il suffisso ` (2)`. Avanzamento e Annulla sono disponibili; annullando non resta nulla.
- Ogni conversione produce un report `conversione-….txt/.json` nella cartella Report.

## Come si usa dalla finestra

1. Apri `BluRayRemuxStudio.exe` e scegli la scheda **Converti file video**.
2. Premi **Sfoglia…** oppure scrivi il percorso e premi **Analizza**: compaiono le tracce trovate e il piano del preset scelto.
3. Scegli il preset. "MP4 compatibile" è disattivato, con il motivo indicato accanto, se i componenti multimediali di Windows mancano (ad esempio nelle edizioni N senza Media Feature Pack, caso non provato).
4. Indica la destinazione e il nome del file, poi premi **Converti e verifica**. Se il piano contiene esclusioni, il programma le elenca e chiede conferma.

## Riga di comando (senza finestra)

L'eseguibile è un'app a finestre: i messaggi della riga di comando si vedono solo se l'output viene reindirizzato su file o pipe, ed è scritto in UTF-8.

```powershell
.\BluRayRemuxStudio.exe --analizza-file "D:\video\clip.mkv" > analisi.txt
```

```powershell
.\BluRayRemuxStudio.exe --converti "D:\video\clip.mkv" --preset mp4-compatibile --destinazione "D:\uscita" --accetta-esclusioni > esito.txt; $LASTEXITCODE
```

- Preset: `copia-mkv`, `copia-mp4`, `mp4-compatibile`.
- Opzioni: `--nome <nome senza estensione>`, `--accetta-esclusioni`, `--settings <file.json>`.
- Codici di uscita: `0` verificato e pubblicato, `1` errore o non conforme, `2` parametri errati, `3` bloccato o in attesa di conferma, `4` annullato.
- Le opzioni `--prova-annulla-al <percentuale>` e `--prova-decodifica-secondi <s>` servono solo per il collaudo.

## Formati PROVATI (almeno un caso riuscito dall'eseguibile)

Ogni riga è un test che avvia `BluRayRemuxStudio.exe --converti` e ricontrolla il file prodotto con un lettore separato. La colonna "Clip sintetica" indica cosa è stato provato davvero: il supporto non va esteso oltre quello.

### Copia senza perdita

| Sorgente | Destinazione | Test | Clip sintetica e controlli |
| --- | --- | --- | --- |
| MKV | MP4 | `conv-mkv-copia-mp4` | H.264 + AAC di Media Foundation, SRT, 2 capitoli, titolo, percorso con spazi e "è". Campioni identici, lingue, tx3g con il testo, nomi dei capitoli, moov in testa. Senza conferma termina con codice 3, perché il titolo non è trasferibile. |
| MKV con muxing realistico | MKV | `conv-mkv-reale-copia-mkv` | BlockGroup con ReferenceBlock, lacing EBML, cluster e segmento di dimensione sconosciuta, header stripping, B-frame (payload video sintetico). Campioni e tempi di presentazione identici. |
| MKV con B-frame | MP4 | `conv-mkv-bframe-copia-mp4` | Come sopra. DTS ricostruito e crescente, ctts, tempi relativi identici, prefisso di header stripping reinserito. Prova di decodifica disattivata (payload non decodificabile). |
| MKV HEVC HDR10 + Dolby Vision P8 | MP4 | `conv-hdr-dv-copia-mp4-metadati` | Payload HEVC fittizio, E-AC-3. Conservati PQ, BT.2020, mastering display, MaxCLL/MaxFALL e dvcC profilo 8; il report non promette la certificazione DV. Prova di decodifica disattivata. |
| MKV con PGS | MKV / MP4 | `conv-consenso-pgs` | In MP4 il PGS viene escluso solo dopo conferma (senza conferma codice 3); in MKV resta. |
| MP4 | MKV | `conv-mp4-copia-mkv` | Clip di Media Foundation, lingua francese, capitoli. Campioni identici; il risultato viene decodificato da Media Foundation. |
| MP4 | MP4 | `conv-mp4-copia-mp4` | Clip di Media Foundation. I suoi tag udta/meta (Xtra) vengono dichiarati e serve la conferma; moov in testa; decodificata. |
| MOV | MKV | `conv-mov-copia-mkv` | MOV prodotto dal writer MP4 interno con brand `qt  `. Campioni identici, lingua, decodifica. |
| MOV ruotato di 90° | MP4 | `conv-mov-ruotato-copia-mp4` | Come sopra, con matrice di 90°: la rotazione resta, campioni identici. |
| WebM | MKV | `conv-webm-copia-mkv` | VP9/Opus **fittizi**: provato solo il contenitore. Campioni identici. |
| MKV con contenuto ma estensione .mp4 | MP4 | `conv-estensione-diversa-dal-contenuto` | Contenitore riconosciuto dal contenuto, differenza segnalata. |

### MP4 compatibile (ricodifica H.264 + AAC con Media Foundation)

| Sorgente | Test | Clip sintetica e controlli |
| --- | --- | --- |
| MP4 (H.264 + AAC) | `conv-compatibile-mp4` | H.264 profilo ≤ 4.2, AAC-LC stereo, durata, moov in testa, decodifica. Il contenuto del frame 0 è al suo posto e il nome predefinito è "… - compatibile". |
| MKV (+ SRT, capitoli, lingue) | `conv-compatibile-mkv-sottotitoli-capitoli` | Lingua audio, sottotitoli tx3g in italiano e 2 capitoli conservati. |
| MOV ruotato di 90° | `conv-compatibile-mov-rotazione` | Pixel raddrizzati una sola volta: il confronto con la sorgente ruotata in senso orario e antiorario dà uscita 240x320, senza matrice. |
| TS a 188 byte | `conv-compatibile-ts-dvb` | H.264 + AAC ADTS, PAT/PMT/PCR, più un PID di sottotitoli DVB che senza conferma blocca (codice 3) ed è escluso con conferma. |
| M2TS a 192 byte | `conv-compatibile-m2ts` | H.264 + AAC ADTS. |
| AVI | `conv-compatibile-avi` | Solo RGB24 non compresso + PCM. |
| MP4 1440p con AAC a 6 canali | `conv-compatibile-1440p-6canali` | Ridotto a 1920x1080, downmix 5.1 → stereo. |

### Casi negativi, sicurezza e interfaccia (tutti dall'eseguibile, tranne l'interfaccia)

| Caso | Test | Esito atteso e verificato |
| --- | --- | --- |
| MP4 cifrato (`encv`) | `conv-cifrato-rifiutato` | Codice 3 con tutti e tre i preset, nessun file |
| MP4 frammentato | `conv-frammentato-rifiutato` | Codice 3, nessun file |
| File casuale con estensione .mp4 | `conv-non-riconosciuto` | Codice 3 "non riconosciuto" |
| MKV troncato | `conv-mkv-troncato` | Codice 3, troncamento indicato |
| HDR10/DV, HDR solo nell'SPS, HEVC senza trasferimento → MP4 compatibile | `conv-hdr-compatibile-bloccata` | Codice 3 con il motivo, nessuna conversione in SDR |
| WebM con flussi non decodificabili → MP4 compatibile | `conv-webm-compatibile-non-decodificabile` | Codice 3 prima di scrivere |
| WebM (VP9/Opus) → copia MP4 | `conv-webm-copia-mp4-bloccata` | Codice 3 "VP9" |
| MOV ruotato → copia MKV | `conv-mov-ruotato-copia-mkv-bloccata` | Codice 3 "ruotato" |
| TS → copia senza perdita | `conv-ts-copia-non-implementata` | Codice 3 "non implementata" |
| Stesso nome due volte | `conv-nessuna-sovrascrittura` | Secondo file con " (2)", primo intatto (hash e data) |
| Annulla durante la copia / la ricodifica | `conv-annulla-copia`, `conv-annulla-compatibile` | Codice 4, nessun file, temporaneo rimosso |
| Parametri errati | `conv-parametri-cli` | Codice 2, file inesistente codice 3 |
| Flusso completo dalla finestra | `conv-ui-scheda-converti` | Analisi, piano con esclusioni, domanda di conferma, file pubblicato e verificato (in-process, con le risposte simulate dall'aggancio di test già esistente) |

## Formati NON implementati o solo proposti

| Cosa | Stato |
| --- | --- |
| Copia senza perdita da TS/M2TS e AVI | **Non implementata**: viene bloccata e il programma propone "MP4 compatibile". Per i dischi resta la sezione BDMV. |
| VP8/VP9/AV1, Opus/Vorbis/FLAC, DTS/TrueHD/PCM **in MP4** (copia) | Non implementata: blocco o esclusione dichiarata; la copia in MKV resta possibile. |
| WebM con VP9/Opus **reali** → MP4 compatibile | **Non provato**: non c'è un codificatore VP9 per generare la clip. Dipende dai decodificatori di Windows; se la prova iniziale non decodifica, il preset si blocca. |
| HEVC SDR → MP4 compatibile | **Non provato**: serve l'estensione video HEVC di Windows, che non viene installata. Senza l'estensione il preset si blocca con il motivo. |
| AC-3 / E-AC-3 / MP3 come sorgente di "MP4 compatibile" | Non provato: nessuna clip sintetica di questo tipo nel collaudo. |
| Sorgenti interlacciate, a frame rate variabile, con più tracce audio in "MP4 compatibile" | Non provato. È gestito nel codice: deinterlacciamento di Media Foundation dichiarato nel piano, più tracce AAC. |
| Tone mapping HDR → SDR, Dolby Vision in MP4 compatibile | Non implementato: blocco esplicito. |
| Sottotitoli immagine (PGS, VobSub) in MP4 / OCR in SRT | Non implementato: esclusione con conferma. |
| Stili ASS/SSA e formattazione SRT in MP4 | Rimossi in tx3g e dichiarati nel piano. |
| Tag globali MP4 (udta/meta), titolo, allegati e tag Matroska | Non copiati: esclusione dichiarata con conferma. |
| Rotazione in MKV, edit list MP4 a più segmenti → MKV, capitoli ordinati | Bloccati con il motivo. |
| MP4 frammentati o cifrati | Rifiutati per scelta: niente decrittazione o aggiramento. |
| Riproduzione su TV o telefoni specifici | **Non certificata.** La prova di decodifica usa Media Foundation di questo PC; nessun televisore è stato provato. |

## Esito della suite di test (dall'eseguibile compilato)

Build: `build.cmd` → `build\v-20261219-210644\`. Comando: `tests\BrsAutoTests.exe`.

| | Totale | PASS | FAIL | SKIP |
| --- | --- | --- | --- | --- |
| Prima delle modifiche (stessa macchina) | 66 | 61 | 5 | – |
| Dopo, suite esistente | 66 | 61 | 5 | 0 |
| Dopo, nuovi test del convertitore | 32 | 32 | 0 | 0 |
| **Totale finale** | **98** | **93** | **5** | **0** |

- **I 5 FAIL sono ambientali e già presenti prima delle modifiche:** `ac3-con-e-senza-opzione`, `ac3-conversione-fallita`, `ac3-dalla-finestra`, `ac3-jellyfin` e `ac3-dv-ricavato`. Richiedono le DLL FFmpeg LGPL (`ffmpeg-audio/`), che non fanno parte dei sorgenti pubblici di questa copia e non sono state scaricate.
- **PASS che contengono una parte saltata** (non contano come prova completa): `ac3-dll-sostituite` ("prova di sostituzione SALTATA": DLL alternative assenti), `ac3-dts-non-decodificabile` (parte che richiede FFmpeg) e `autonomia-statica` (controllo della cartella ffmpeg saltato perché la cartella è assente; il resto dei controlli è eseguito).
- Il runner ora distingue **SKIP** da PASS. I test del convertitore che richiedono Media Foundation risulterebbero SKIP su un PC senza quei componenti; qui nessuno è stato saltato.

Per rifare il collaudo:

```powershell
cmd /c .\build.cmd
```

```powershell
.\build\<cartella-appena-creata>\tests\BrsAutoTests.exe --only conv-mkv-copia-mp4,conv-compatibile-mp4
```

## Ricontrollo del pacchetto con le librerie audio

Con le librerie audio della release presenti, il runner ha riportato 98 PASS e 0 FAIL. Il sottocontrollo con DLL alternative non è stato eseguito perché non erano disponibili.

## File toccati

- Nuovi:
  - `src/MediaFoundation.cs`: interop COM con mfplat/mfreadwrite. È l'unico file autorizzato, e il test `autonomia-statica` lo controlla.
  - `src/ConvMedia.cs`, `src/ConvIso.cs`, `src/ConvMkvIn.cs`: modello e lettori.
  - `src/ConvMp4Out.cs`: writer MP4.
  - `src/ConvJob.cs`: piano, copia, verifica, pubblicazione e report.
  - `src/ConvTranscode.cs`: MP4 compatibile.
  - `src/ConvPanel.cs`: scheda dell'interfaccia.
  - `tests/SynthMedia.cs`, `tests/TestsConvert.cs`: clip sintetiche e collaudo.
- Modificati:
  - `src/MainForm.cs`: schede; testo del preset TV per i dischi.
  - `src/Program.cs`: riga di comando `--converti` e `--analizza-file`.
  - `src/Compat.cs`: spiegazione del preset TV.
  - `src/MkvWriter.cs`: nomi dei capitoli, BlockGroup, display size; solo aggiunte.
  - `src/Job.cs`: pubblicazione con estensione.
  - `build.cmd`: nuovi file.
  - `tests/Tests.cs`: SKIP distinto, regola Media Foundation, nuovi test.
