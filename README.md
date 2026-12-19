# BluRay Remux Studio

App portatile per Windows 11 x64 che rimuxa cartelle Blu-ray BDMV non cifrate in MKV. Non rimuove protezioni e non decritta i dischi.

## Scarica e avvia

Dalla sezione [Releases](../../releases) scarica lo ZIP portatile, estrai tutta la cartella e apri `BluRayRemuxStudio.exe`. Non devi compilare, installare FFmpeg o connetterti a Internet. La build non e firmata: non disattivare le protezioni di Windows.

- **Archivio:** copia video, audio e sottotitoli supportati senza ricodificarli. Mantiene HDR e Dolby Vision quando supportati e verificabili.
- **Compatibilita Jellyfin:** crea una copia separata con il video base HDR10 quando disponibile.
- **Audio 5.1 opzionale:** aggiunge una traccia AC-3 da sorgenti DTS/DTS-HD compatibili. Le tracce originali restano nel file.

La riproduzione HDR e Direct Play dipende dal dispositivo. Il pacchetto e stato provato su Windows 11 x64 e in Windows Sandbox senza rete.

## Sorgenti e licenze

Esegui `build.cmd` su Windows per compilare il codice dell'app. Il remux di base funziona senza DLL aggiuntive; l'opzione AC-3 richiede le librerie FFmpeg incluse nella release.

Il codice dell'app e sotto [licenza MIT](LICENSE). Il pacchetto usa codice di [FFmpeg](https://ffmpeg.org/) con licenza [GNU LGPL 2.1 o successiva](https://www.gnu.org/licenses/old-licenses/lgpl-2.1.html). Nello stesso ZIP sono disponibili il sorgente corrispondente e la ricetta di compilazione (`sorgenti/ffmpeg-audio/`), i testi delle licenze e le istruzioni per sostituire le DLL (`ffmpeg/`). Il progetto non e affiliato a Dolby, DTS o altri titolari dei marchi citati.
