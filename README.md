# BluRay Remux Studio

Applicazione Windows per rimuxare cartelle Blu-ray BDMV non cifrate in MKV. Non rimuove protezioni e non decritta i dischi.

- Archivio: copia video, audio e sottotitoli supportati senza ricodificarli. Conserva HDR e Dolby Vision quando supportati e verificabili; il remux non garantisce il Direct Play sulla TV.
- Compatibilita Jellyfin: crea una copia separata con il video base HDR10 quando disponibile. Mantiene l'originale.
- Questa anteprima contiene solo codice e test. Non include eseguibili, librerie FFmpeg o film. L'aggiunta opzionale di audio AC-3 da DTS non e disponibile nella build di base.

## Compilazione

Su Windows 11 x64, esegui `build.cmd` nella radice del progetto. Lo script usa il compilatore di .NET Framework incluso in Windows e crea una sottocartella in `build`. Avvia `BluRayRemuxStudio.exe` dalla cartella indicata. La modalita base non richiede altri programmi e funziona offline.

La suite in `tests` usa dati sintetici. Le prove specifiche per le librerie FFmpeg opzionali richiedono tali librerie e non convalidano la build di base.
