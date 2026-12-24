# BluRay Remux Studio

Trasforma una **cartella Blu-ray BDMV non cifrata** in un **file MKV**. Il programma cambia il contenitore senza ricodificare il video: ottieni un file più semplice da archiviare e riprodurre, **senza perdita di qualità video**. Non copia i menu del disco, non rimuove protezioni e non decritta le sorgenti.

## Quale modalità scegliere?

| Modalità | Cosa ottieni |
| --- | --- |
| **Archivio** | Un MKV che conserva video, tracce audio e sottotitoli supportati senza ricodificarli. Mantiene HDR e Dolby Vision quando presenti e supportati. È la scelta per conservare la qualità della sorgente. |
| **Compatibilità Jellyfin** | Una copia separata con il video base HDR10, se disponibile, senza ricodificarlo. È utile se il lettore non gestisce bene il Dolby Vision originale. Non garantisce il Direct Play su ogni TV. |
| **Audio AC-3 5.1 opzionale** | Se il titolo ha una traccia italiana DTS/DTS-HD 5.1 compatibile, puoi aggiungere una traccia AC-3 di compatibilità. L'audio aggiunto è compresso; le tracce originali restano nel file, intatte. |

Un remux non comprime il video, quindi il file può restare grande. La modalità Compatibilità può aiutare il lettore a riprodurlo, ma non risolve necessariamente gli scatti dovuti alla rete.

## Come si usa

1. Scarica lo **[ZIP portatile per Windows 11 x64](../../releases/download/v0.3.0-beta.1/BluRayRemuxStudio-win-x64-beta-multiformato.zip)**, estrai tutta la cartella e apri `BluRayRemuxStudio.exe`.
2. Seleziona la cartella Blu-ray (quella che contiene `BDMV`) e il titolo da salvare.
3. Scegli modalità e destinazione, quindi avvia. Il programma non sovrascrive i file esistenti.

Non serve installare FFmpeg o MakeMKV. Lo ZIP contiene quello che serve e funziona offline. Questa beta è stata collaudata su Windows 11 x64; non è stata provata su TV o telefoni. L'eseguibile non è firmato: non disattivare le protezioni di Windows. Le note e il checksum sono nella [pagina della release](../../releases/tag/v0.3.0-beta.1).

## Converti file video (anteprima di sviluppo)

La scheda **Converti file video** lavora su un singolo file non cifrato: MKV, MP4, MOV, WebM, TS/M2TS e AVI, riconosciuti dal contenuto. Ha tre preset:

- **Copia senza perdita → MKV** e **Copia senza perdita → MP4** cambiano solo il contenitore, senza ricodifica. In MP4 passano solo le tracce compatibili.
- **MP4 compatibile** ricodifica in H.264 + AAC stereo, fino a 1080p, per TV, telefono e PC. Usa i componenti multimediali già presenti in Windows (Media Foundation), senza nulla da installare.

Prima di scrivere il programma mostra cosa non verrebbe trasferito e chiede conferma. I video HDR non vengono convertiti in SDR. Il file viene verificato e pubblicato senza sovrascrivere nulla.

Istruzioni, riga di comando (`--converti`, `--analizza-file`), formati provati e formati non implementati: [CONVERTITORE-FORMATI.md](CONVERTITORE-FORMATI.md).

## Coda di conversione (anteprima di sviluppo)

La scheda **Coda di conversione** elabora molte cartelle BDMV e molti file video, uno alla volta e senza finestre da confermare. Propone il film solo quando è univoco, altrimenti aspetta la tua scelta. Controlla lo spazio libero, non sovrascrive nulla e riprende dopo una chiusura o un crash. La coda si esporta e si importa in JSON o TXT. Non è ancora in una release.

Istruzioni, stati, risultati del collaudo e limiti: [CODA-CONVERSIONE.md](CODA-CONVERSIONE.md).

## Verifica una copia sul NAS (anteprima di sviluppo)

Dopo aver trasferito o rinominato un MKV, premi **Verifica copia MKV…**, scegli il report originale `.json` o `.txt` e poi la copia del film sul NAS o su un altro disco. L'app non cerca film sul NAS e non apre i percorsi scritti nel report. Se non hai il report accanto al film, trovi quelli delle conversioni nella cartella **Report** indicata in **Diagnostica**. Funziona anche con i report già prodotti dalla versione 0.1.0.

Il controllo legge la dimensione e, se corrisponde, ricalcola l'impronta SHA-256 dell'intero file a blocchi. Puoi annullare senza modificare nulla. **Identica** significa che la copia coincide con l'MKV del report, non che il report sia autenticato, che il Dolby Vision sia certificato o che la TV riproduca il film senza scatti. Se un remux era **NON VERIFICATO**, rimane tale. Una differenza può anche indicare che hai scelto il report di un'altra versione del film.

Per automatizzare il controllo senza interfaccia: `BluRayRemuxStudio.exe --verifica-copia "report.json" "copia.mkv"`. Codici di uscita: `0` identica, `1` dimensione o contenuto diversi, `2` controllo impossibile o parametri errati. Nessun programma esterno necessario.

## Sorgenti e licenze

Esegui `build.cmd` su Windows per compilare il codice dell'app. Il remux di base funziona senza DLL aggiuntive; l'opzione AC-3 richiede le librerie FFmpeg incluse nella release.

Il codice dell'app è sotto [licenza MIT](LICENSE). Il pacchetto usa codice di [FFmpeg](https://ffmpeg.org/) con licenza [GNU LGPL 2.1 o successiva](https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html). Nello stesso ZIP sono disponibili il sorgente corrispondente e la ricetta di compilazione (`sorgenti/ffmpeg-audio/`), i testi delle licenze e le istruzioni per sostituire le DLL (`ffmpeg/`). Il progetto non è affiliato a Dolby, DTS o altri titolari dei marchi citati.
