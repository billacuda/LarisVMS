# Rilevamento IA

Rilevamento di oggetti sul nodo: modelli, hardware, soglie, istantanee e backend esterno.

Ogni nodo può eseguire il rilevamento di oggetti in tempo reale sulle sue telecamere. Gli oggetti rilevati ottengono riquadri di delimitazione dal vivo, un segno colorato sulla timeline, un badge sul riquadro dal vivo e un’istantanea ritagliata. Un rilevamento conta anche come movimento per la registrazione in modalità Movimento. Il rilevamento viene eseguito in un processo separato, quindi un problema di GPU o driver non ferma mai la registrazione.

Lo attivi per telecamera con **Osserva gli oggetti su questa telecamera**. Bastano solo **5–7 fps per telecamera** per un rilevamento accurato, quindi limiti lì la [frequenza fotogrammi](#thresholds) per contenere il carico sulla GPU. I valori predefiniti globali sono in **Impostazioni → Rilevamento IA**. Nodi e telecamere possono sostituirne la maggior parte.

## Hardware

Un unico pacchetto del nodo copre ogni macchina. All’avvio, il servizio di visione sceglie un backend per l’hardware che trova:

| Hardware | Windows | Linux | Richiesto sul nodo |
|---|---|---|---|
| GPU NVIDIA | CUDA (ripiega su DirectML) | CUDA (ripiega sulla CPU) | CUDA 12 e cuDNN 9 (vedere i requisiti sotto) |
| GPU Intel | OpenVINO (ripiega su DirectML) | OpenVINO (ripiega sulla CPU) | Un driver grafico Intel aggiornato; su Linux, il compute runtime di Intel (`intel-opencl-icd`) |
| GPU AMD | DirectML | CPU | Un driver GPU aggiornato |
| Nessuna GPU | CPU | CPU | Nulla |

La pagina di modifica del nodo mostra gli acceleratori rilevati e la sua impostazione **Acceleratore** può forzarne uno. I modelli non sono mai inclusi. Un nodo preleva dal server i modelli YOLOX integrati, e gli altri modelli vanno in `C:\ProgramData\LarisVMS\models` (Windows) o `/var/lib/larisvms/models` (Linux) sul nodo.

Debian 13 non ha il pacchetto `intel-opencl-icd`. Installi quello delle versioni pubblicate da Intel, con i passaggi indicati nella loro pagina: [26.27.39122.11](https://github.com/intel/compute-runtime/releases/tag/26.27.39122.11) per Core di 11ª generazione (Tiger Lake), Arc e successivi, oppure [24.35.30872.36](https://github.com/intel/compute-runtime/releases/tag/24.35.30872.36) per la grafica precedente. L’immagine Docker del nodo li contiene già entrambi.

Requisiti NVIDIA per il backend CUDA (ONNX Runtime 1.24, compilato con CUDA 12.8):

| | Linux | Windows |
|---|---|---|
| Driver NVIDIA | 570.26 o successivo | 570.65 o successivo |
| CUDA | 12.8 o un 12.x successivo | 12.8 o un 12.x successivo |
| cuDNN | 9.x | 9.x |
| GPU | Turing (serie RTX 20, serie GTX 16) o successiva; Pascal e Maxwell richiedono cuDNN 9.10.2 o precedente | uguale |
| TensorRT (facoltativo) | 10.x | 10.x |

La pagina **Nodi** avvisa quando il driver NVIDIA di un nodo è troppo vecchio per CUDA. Su Linux, installi CUDA e cuDNN dal repository apt o dnf di NVIDIA (`cuda-libraries-12-8` e `libcudnn9-cuda-12`); il nodo li trova tramite il percorso delle librerie di sistema o in `/usr/local/cuda/lib64`. L’accelerazione GPU su Linux non è ancora stata provata su hardware reale.

## Moduli acceleratori di IA

Un nodo senza una GPU potente può eseguire il rilevamento degli oggetti su un chip di IA dedicato. **La modalità automatica non ne sceglie mai uno**: lo scelga nell’impostazione **Acceleratore** del nodo. La pagina di modifica del nodo elenca i moduli trovati.

| Modulo | Piattaforme | Modello integrato | Modelli propri | Da installare sul nodo |
|---|---|---|---|---|
| **Intel NPU** (Core Ultra) | Windows, Linux | YOLOX, come su una GPU | `.onnx` con dimensione di input fissa | Il driver Intel NPU (Linux: `intel-npu-driver`, kernel 6.3 o successivo) |
| **Google Coral Edge TPU** (USB, PCIe, M.2) | Linux | SSDLite MobileDet (COCO, 320 px) | `*_edgetpu.tflite` | `libedgetpu1-std`; per PCIe/M.2 anche `gasket-dkms` |
| **Hailo-8 / Hailo-8L** | Linux | nessuno | `.hef` compilato per il Suo chip | HailoRT 4.20 e `hailort-pcie-driver` (dall’area sviluppatori di Hailo) |
| **Rockchip NPU** (sperimentale) | Schede ARM64 | nessuno | `.rknn` | `librknnrt`; richiede una build ARM64 del nodo, che non esiste ancora |

- **Cosa viene eseguito dove.** Su un Coral, un Hailo o una NPU Rockchip, solo il rilevamento degli oggetti viene eseguito sul modulo. I volti vengono eseguiti sulla GPU che il nodo userebbe altrimenti, o sulla CPU. Sull’Intel NPU entrambi vengono eseguiti sulla NPU.
- **Modello integrato.** Solo il Coral ne ha uno. Viene scaricato dal server la prima volta, come YOLOX, dai dati di test Coral di Google.
- **Un modello per l’Hailo.** Scarichi un HEF dall’[Hailo Model Zoo](https://github.com/hailo-ai/hailo_model_zoo), compilato per il Suo chip (Hailo-8 e 8L richiedono ciascuno il proprio) e per la Sua versione di HailoRT. Lo metta nella cartella dei modelli con un file `.json` di accompagnamento con lo stesso nome. Se è l’unico, viene usato senza sceglierlo. Per YOLOv6n, `yolov6n.json` è `{ "decoder": "HailoNms", "inputSize": 640, "labels": "coco80" }`. Controlli la licenza del modello: molti modelli del Model Zoo sono sotto GPL.
- **Solo fotogrammi interi.** Questi chip accettano un’immagine di dimensione fissa per chiamata, quindi l’adattamento **Slice** non si applica: ridimensionano l’intero fotogramma con bande.
- **Condivisione.** Un modulo serve tutte le telecamere del nodo, un fotogramma alla volta. Un Coral elabora in tutto circa 100 fotogrammi al secondo. Quando le telecamere ne chiedono di più, i fotogrammi vengono scartati anziché ritardati, e il log del nodo lo indica. Abbassi la **frequenza fotogrammi di rilevamento** o sposti delle telecamere su un altro nodo. La pagina **Nodi** mostra il modulo accanto al nodo, con quanto attendono i fotogrammi.
- **Modelli propri.** Metta il file nella cartella dei modelli con un file `.json` di accompagnamento con lo stesso nome, poi scelga **Modello personalizzato** e lo selezioni:

```json
{ "decoder": "TfLiteSsd", "inputSize": 320, "labels": "coco90" }
```

`decoder` è `TfLiteSsd` (post-elaborazione del rilevamento TFLite: SSD, EfficientDet-Lite), `Yolo` (esportazioni YOLOv8/11), `HailoNms` (un HEF con NMS sul chip) o `RknnYolo` (YOLOv8 di rknn_model_zoo). `labels` è `"coco80"`, `"coco90"` (la mappa COCO a 90 posizioni di TensorFlow), un array o un `labelsFile` nella cartella dei modelli. `channelOrder` è `"RGB"` (predefinito) o `"BGR"`.

**In Docker**, passi il dispositivo al container (le righe sono in `compose.node.yml`): `/dev/apex_0` per un Coral PCIe, l’intero `/dev/bus/usb` per un Coral USB (ricompare a un nuovo indirizzo una volta caricato il firmware), `/dev/hailo0` più la libreria HailoRT dell’host per un Hailo, o `/dev/accel` per un Intel NPU. L’immagine del nodo contiene già il runtime Coral. Con i pacchetti Linux, l’utente del nodo viene aggiunto ai gruppi usati da questi dispositivi, e viene installata una regola per il Coral USB.

Il supporto per Coral e Hailo non è ancora stato testato su hardware reale.

## Backend lento

Se un nodo NVIDIA non può usare CUDA, il rilevamento IA ripiega su DirectML (sulla CPU su Linux), che è diverse volte più lento. Vengono analizzati meno fotogrammi, la GPU si scalda e oggetti veloci come le auto di passaggio possono non essere rilevati. La pagina **Nodi** mostra allora **⚠️ IA su DirectML** accanto al nodo, con il motivo, e i Super Admin ricevono una notifica.

La causa abituale è un cuDNN mancante, o un driver NVIDIA più vecchio di quanto richieda CUDA 12.8. Su Windows, installi CUDA Toolkit 12.x e cuDNN 9.x per CUDA 12 sul nodo, dal download di cuDNN di NVIDIA o con `pip install nvidia-cudnn-cu12`. Su Linux, installi `cuda-libraries-12-8` e `libcudnn9-cuda-12` dal repository di NVIDIA. Il nodo li trova entro 10 minuti (su Windows li copia accanto al suo backend IA) e riavvia il rilevamento su CUDA.

## Famiglie di modelli

Il modello viene eseguito una volta per nodo e serve tutte le telecamere di quel nodo, quindi le impostazioni del modello sono per nodo, non per telecamera.

- **Auto / YOLOX**: il valore predefinito. Veloce, non richiede letterbox e funziona bene su GPU a basso consumo e non NVIDIA. **Dimensione YOLOX** va da Nano (il più veloce) a X (il più accurato). Usi Nano o Tiny su macchine a basso consumo e L o X su GPU potenti.
- **D-FINE**: sperimentale. I risultati possono essere imprevedibili e gli oggetti a cavallo di due tile in modalità Slice possono essere persi o duplicati. **Pesi**: Obj2Coco conosce 80 tipi di oggetto (piccolo o medio) e Obj365 ne conosce 365.
- **Personalizzato**: qualsiasi modello `.onnx` inserito nella cartella dei modelli del nodo. Vedere [Modelli personalizzati](#custom-models).

Cambiare il modello riavvia il rilevamento di ogni telecamera.

## TensorRT

**D-FINE TensorRT** fa qualcosa solo quando il nodo ha TensorRT attivato (`Vision:EnableTensorRt`) e l’SDK TensorRT 10.x installato. **FP32** offre un’accelerazione sicura. **FP16** è il più veloce; se il motore di una telecamera va in overflow in FP16, si ricostruisce automaticamente in FP32. Il primo avvio a ciascuna risoluzione di telecamera richiede diversi minuti per costruire il motore.

## Modelli personalizzati

Inserisca un file `.onnx` in `C:\ProgramData\LarisVMS\models` (Windows) o `/var/lib/larisvms/models` (Linux) sul nodo; su Linux, si assicuri che l’account larisvms possa leggerlo. Se i metadati del modello descrivono il suo decodificatore, la dimensione di input e le etichette, funziona subito. Altrimenti aggiunga un file `.json` con lo stesso nome che fornisca ciò che manca. **Aggiorna** elenca ogni modello trovato dai nodi e segnala quelli con metadati incompleti. Un modello con un avviso può essere selezionato ma non verrà eseguito finché l’avviso non è risolto.

## Adattamento delle proporzioni

Come il fotogramma di una telecamera si adatta all’input quadrato del modello:

- **Letterbox** (predefinito): mantiene le proporzioni e riempie con barre nere.
- **Stira**: schiaccia il fotogramma per riempire il quadrato, il che deforma le forme.
- **Slice**: taglia il fotogramma in quadrati sovrapposti a risoluzione piena. È ideale per oggetti piccoli o distanti su telecamere grandangolari, ma costa circa 2× il lavoro su una telecamera 16:9. Richiede la pre-elaborazione su GPU e la attiva automaticamente. Su una GPU Intel (OpenVINO) usa invece **Letterbox**: lì Slice elabora ogni riquadro separatamente e usa molta più CPU e GPU.

La **pre-elaborazione dei fotogrammi su GPU** sposta la conversione dei colori dalla CPU alla GPU, il che aiuta sui nodi con molte telecamere.

## Soglie

- **Confidenza**: il punteggio minimo perché un rilevamento conti. Più basso rileva più oggetti ma aggiunge falsi positivi. La aumenti su una telecamera che rileva male qualcosa di continuo.
- **IoU**: quanto due riquadri devono sovrapporsi per essere uniti come un unico oggetto.
- **Flusso di rilevamento**: Secondario è più leggero; Principale vede più dettagli.
- **Orientamento**: alcune telecamere montate nei corridoi segnalano un flusso orizzontale ma inviano video verticale. Imposti **Verticale** su quelle telecamere perché rilevamento e istantanee non vengano schiacciati.
- **Frequenza fotogrammi di rilevamento massima**: fotogrammi al secondo per telecamera che raggiungono il modello. **5–7 fps bastano per un rilevamento e un tracciamento accurati.** Frequenze più alte aggiungono carico alla GPU senza migliorare i risultati. 0 è nessun limite.

## Istantanee

Ogni oggetto tracciato ottiene un’istantanea, ritagliata dal suo fotogramma migliore.

- **Timeout di inattività**: per quanto tempo un oggetto può restare non visto prima che la sua istantanea si chiuda.
- **Segnala gli oggetti fermi**: segnala anche gli oggetti presenti ma fermi, come un’auto parcheggiata.
- **Precisione del movimento delle istantanee**: chiude un’istantanea poco dopo che il suo oggetto se ne va, così un oggetto successivo dello stesso tipo non viene unito a essa. **Tolleranza di uscita** è quanto attendere. Se è troppo breve, un oggetto che si ferma viene diviso in due istantanee.
- **Margine di ritaglio dell’istantanea**: spazio extra attorno all’oggetto, come percentuale del suo riquadro.

Più oggetti dello stesso tipo in un’istantanea compaiono come un conteggio (×2). Ciascuno è inoltre conservato separatamente con i propri colori e la propria velocità.

## Colori degli oggetti

Il colore di ogni oggetto tracciato è letto dal suo fotogramma più nitido: un colore per veicoli, animali e altri oggetti, e colori di maglia e pantaloni per le persone. Le istantanee mostrano un badge per ciascuno, dipinto in quel colore, e le sezioni **Colore**, **Maglia** e **Pantaloni** del filtro Istantanee restringono i risultati ai colori che seleziona. Anche gli avvisi di rilevamento possono filtrare per colore.

I colori provengono dall’immagine, non dal modello, quindi funzionano con qualsiasi rilevatore. Anche i colori appena fuori dal riquadro vengono campionati e messi da parte, così il prato attorno a un cane o la strada attorno a un’auto non prevalgono. Restano comunque stime al meglio: scene affollate, oggetti sovrapposti e illuminazione possono dare il colore sbagliato. L’illuminazione conta di più: ombra, fari e bilanciamento del bianco alterano i colori, e un’auto grigio chiaro può risultare argento o bianca. Finché una telecamera è in modalità notte in bianco e nero (IR), non viene registrato alcun colore. Li disattivi con **Colori degli oggetti** in **Impostazioni → Rilevamento IA**.

## Controlli di velocità

Un controllo di velocità cronometra gli oggetti tra due linee attraverso una strada. Nella pagina **Controlli di velocità** della telecamera (da **Telecamere → Modifica**), faccia clic su **Nuovo controllo di velocità**, faccia clic sulle due estremità della linea **A**, poi sulle due estremità della linea **B**, e inserisca la distanza reale tra le linee, misurata lungo la strada. Ogni oggetto tracciato che attraversa entrambe le linee ottiene una velocità, mostrata sul suo riquadro dal vivo e sulla sua istantanea. **Direzione** cronometra in entrambi i sensi per impostazione predefinita; scelga **Solo da A a B** o **Solo da B ad A** per cronometrare una corsia di una strada a doppio senso. Le **Unità di velocità** (km/h o mph) sono in **Impostazioni → Rilevamento IA**.

Un oggetto cronometrato da un controllo viene registrato come in movimento anche se altrimenti sembra fermo, come un veicolo che va dritto verso la telecamera. Il cronometraggio usa il centro del lato inferiore di ciascun riquadro, dove l’oggetto tocca il suolo, quindi tracci le linee sulla superficie stradale. Per una buona misura:

- Tracci le linee perpendicolari alla direzione di marcia, su terreno piano, e il più distanti possibile compatibilmente con l’inquadratura, finché gli oggetti restano ben visibili.
- Misuri la distanza con cura: la percorra a passi o usi lo strumento di misura di una mappa.
- Verifichi una volta con un veicolo che passa a una velocità nota e regoli la distanza se la lettura è sbagliata.

Le letture sono stime. La frequenza fotogrammi di rilevamento della telecamera limita la precisione del cronometraggio di un attraversamento, quindi controlli corti e veicoli veloci sono i meno accurati. Salvare un controllo riavvia il rilevamento IA della telecamera.

Un controllo può avere un **limite di velocità** (facoltativo). Le velocità superiori sono mostrate in rosso e contate separatamente nella mappa di calore delle velocità.

Le velocità misurate compaiono in diversi punti:

- **Visualizzazione dal vivo**: sul riquadro di ogni oggetto mentre è in vista.
- **Istantanee**: un badge ⏱ sulla scheda e un filtro **Velocità** («pari o oltre») nell’elenco dei filtri.
- **Riproduzione**: un segno sulla timeline a ogni misura (rosso se oltre il limite; passi sopra per i dettagli) e un badge sul video mentre l’oggetto è sullo schermo.
- **Dashboard**: il widget **Registro delle velocità** mostra le misure più recenti. Faccia clic sul suo titolo per il registro completo, con ordinamento, filtro e download CSV.
- **Attività**: passi a **Velocità** per una mappa di calore di velocità media, velocità massima, numero oltre il limite o numero misurato, per giorno e ora. La cronologia viene conservata quanto la cronologia delle attività, molto dopo che i filmati sono spariti.
- **Avvisi**: una regola «Velocità oltre un limite».

## Movimento

Istantanee, avvisi e riquadri dal vivo **In movimento** contano solo gli oggetti che stanno andando da qualche parte. Il riquadro di un rilevatore tremola un po’ da un fotogramma all’altro anche attorno a un’auto parcheggiata, quindi pochi pixel di variazione non bastano. **Rilevamento del movimento** in **Impostazioni → Rilevamento IA**, o per telecamera in **Telecamere → Modifica**, decide come viene giudicato.

**Standard** (il valore predefinito) esamina la forma del percorso recente di ciascun oggetto:

- Qualsiasi cosa si muova con costanza in una direzione conta nel giro di pochi fotogrammi (circa mezzo secondo a 7 fps), che sia un’auto che attraversa la vista in meno di un secondo o un camion che esce da un passo carrabile. I passi di ciascun oggetto sono confrontati con quanto tremola il suo stesso riquadro, quindi un oggetto grande non deve percorrere più strada di uno piccolo.
- Qualcosa che avanza più lentamente di quanto tremola il suo riquadro, una frazione del passo di una camminata, conta una volta che il suo percorso ha seguito una linea costante per un paio di secondi. Il tremolio va avanti e indietro, quindi non costruisce mai una linea.
- Quanta strada deve fare un oggetto cresce con la sua dimensione, ma più lentamente della dimensione stessa. Un grande camion non deve prima attraversare metà della propria lunghezza.
- Un oggetto che entra dal bordo dell’immagine, o esce da dietro un palo o un albero, è giudicato dal lato del suo riquadro che è in vista.
- Un oggetto che va dritto verso la telecamera o si allontana conta man mano che cresce o si rimpicciolisce.
- Il riquadro di un’auto parcheggiata che cambia mentre qualcuno ci passa davanti non conta.

La **Sensibilità al movimento** (solo Standard) è **Normale** per impostazione predefinita. **Alta** rileva il movimento prima e **Bassa** ignora più tremolio. La abbassi su una telecamera in cui un’auto parcheggiata o un cespuglio che ondeggia sono segnalati come in movimento, e la alzi dove gli oggetti lenti vengono persi.

Un riquadro che cambia semplicemente forma, come quello di una pianta in vaso quando il rilevatore include le foglie un momento e non il successivo, o quello di un’auto parcheggiata quando qualcosa le passa davanti, non conta. Il movimento deve accumularsi sui fotogrammi, non avvenire in un unico salto.

**Legacy** è la regola precedente: un oggetto conta quando il suo centro si è spostato della metà della dimensione del suo riquadro entro 2 secondi. La usi se Standard si comporta male su una telecamera.

Un oggetto che era in movimento e sparisce dietro un albero, un palo o un’auto parcheggiata resta lo stesso oggetto quando riemerge più avanti sulla stessa linea entro circa 30 fotogrammi analizzati (circa 5 secondi a 6 fps), quindi viene contato una volta e mantiene un solo percorso. Deve anche essere lo stesso tipo di oggetto e di dimensione simile, e il suo colore deve corrispondere quando entrambi si possono determinare. Qualcosa che riemerge andando in un’altra direzione, o dopo più tempo, è un nuovo oggetto.

## Oggetti in movimento

Il percorso di ogni oggetto in movimento attraverso l’immagine viene conservato con il suo evento, per la mappa di calore **Scena** della pagina Attività.

**Oggetti in movimento** in **Impostazioni → Rilevamento IA** sceglie quali tipi di oggetto possono contare come in movimento. Per impostazione predefinita sono **Persone**, **Veicoli** e **Animali**. Tutto il resto viene comunque rilevato e appare come riquadro fermo con **Fermo** attivo, ma non conta mai come in movimento, quindi non può avviare un’istantanea o un avviso. Scelga altri oggetti uno per uno nell’elenco **Altri oggetti**: un pacco consegnato di solito appare come valigia, zaino o borsetta. Per un modello personalizzato, digiti i suoi nomi di oggetto, separati da virgole.

## Oggetti ignorati

**Oggetti ignorati** in **Impostazioni → Rilevamento IA** disattiva del tutto alcuni tipi di oggetto. Vengono scartati non appena il modello li segnala, quindi non ottengono mai un riquadro, un’istantanea, un evento o un avviso. Lo usi per le cose che il modello sbaglia di continuo sulle Sue telecamere, come una terrazza che scambia per un aereo. Selezioni intere categorie (**Persone**, **Veicoli**, **Animali** e **Altri oggetti**) o singoli oggetti dall’elenco. Corrisponde l’ortografia di entrambi i modelli, quindi ignorare **airplane** ignora anche **aeroplane**. Per un modello personalizzato, digiti i suoi nomi di oggetto, separati da virgole.

La pagina **Modifica** di una telecamera può scegliere un proprio elenco invece di quello globale: scelga **Scegli per questa telecamera** in **Oggetti ignorati**. Non scegliere nulla lì rileva tutto su quella telecamera, anche ciò che l’elenco globale ignora. Salvare riavvia il rilevamento di quella telecamera, il che reimposta solo il tracciamento.

## Jitter

La **soglia di jitter** è il più piccolo movimento in pixel che conti, qualunque sia la dimensione dell’oggetto. In modalità Legacy, il **rifiuto del jitter degli oggetti fermi** attenua il tremolio di un veicolo parcheggiato lontano; può anche mantenere come fermo un oggetto davvero lento, per questo è disattivato per impostazione predefinita. Non si applica a Standard, che gestisce da sé il tremolio.

## Volti

Il rilevamento dei volti cerca il volto di ogni persona tracciata e riconosce le persone a cui ha dato un nome. È disattivato per impostazione predefinita: lo attivi in **Impostazioni → Rilevamento IA → Volti**, oppure per una telecamera con **Rilevamento dei volti** nella sua pagina **Modifica**. Funziona solo sulle telecamere con il rilevamento IA attivo, perché cerca i volti sulle persone che quel rilevamento traccia.

- **Un volto per passaggio.** Mentre una persona è tracciata, il suo volto viene guardato alcune volte al secondo e si conserva solo la vista migliore: la più grande, la più nitida, la più frontale. Chi passa dietro un albero e riesce sullo stesso percorso resta una sola persona, con un solo volto, non una pila di volti quasi identici.
- **Le istantanee mostrano il volto.** Appena viene visto un volto nitido, l’istantanea della persona viene presa da quel fotogramma, a piena risoluzione, e una ripresa successiva della sua schiena non la sostituisce più. Solo una vista migliore lo fa: un volto riconosciuto batte uno sconosciuto, poi vince il volto più nitido e più frontale.
- **Piena risoluzione.** I fotogrammi di rilevamento sono larghi solo circa 640 pixel, troppo pochi per un volto a più di qualche metro, quindi una telecamera con i volti attivi prende anche alcuni fotogrammi al secondo a piena risoluzione dallo stesso flusso, solo per i volti. Vengono separati dalla stessa decodifica del rilevamento, quindi il flusso viene comunque decodificato una sola volta. I volti hanno bisogno di pixel: il flusso **Principale**, o un flusso secondario di almeno 720p (**Flusso di rilevamento** nella pagina **Modifica** della telecamera), funziona meglio.
- **Vengono mantenuti solo i volti nitidi.** Un volto troppo piccolo, sfocato o di profilo per riconoscere qualcuno viene ignorato: non viene salvato, riconosciuto né usato per un’istantanea. Due impostazioni in **Impostazioni → Rilevamento IA → Volti**, per tutte le telecamere, fissano la soglia. **Volto più piccolo da mantenere** va da 40 a 120 pixel di altezza (40 per impostazione predefinita). **Nitidezza minima dei volti** (35% per impostazione predefinita) pesa la nitidezza, quanto il volto è frontale, la sua dimensione e quanto era sicuro il rilevatore. Passi il mouse su un volto nelle pagine **Persone** per vederne la nitidezza. Se compaiono ancora volti poco nitidi, la aumenti; se ne mancano di nitidi, la abbassi. I volti devono avere punti di riferimento disposti come in un volto (gli occhi sopra il naso, il naso sopra la bocca), così la nuca o la sommità della testa non vengono scambiate per un volto, e una **Confidenza del rilevamento dei volti** del 75% per impostazione predefinita. **Rimuovi volti poco nitidi** nella pagina **Persone** elimina i volti salvati sotto la confidenza di rilevamento attuale, anche quelli assegnati a mano, e i volti sotto la nitidezza attuale, tranne quelli assegnati a mano e le immagini scelte.
- **Raggruppamento.** I volti simili vengono raggruppati automaticamente in persone, come fanno le app di foto. Un gruppo nasce quando si trovano tre volti simili (**Volti per creare un gruppo**), e **Distanza di raggruppamento** stabilisce quanto devono somigliarsi.
- **Assegnare un nome.** La pagina **Persone** mostra ogni gruppo. Gli dia un nome, e quella persona viene riconosciuta su ogni telecamera da quel momento: dal vivo, nelle istantanee, nella pagina Attività e negli avvisi. Ogni nome appartiene a una sola persona: se un gruppo risulta essere qualcuno che ha già un nome, lo unisca a quella persona invece di dargli lo stesso nome. **Aggiungi una persona da una foto** dà un nome a qualcuno prima ancora che passi davanti a una telecamera. Per cambiare l’immagine di una persona, apra **Cambia immagine da un’istantanea** nella sua pagina e scelga una delle istantanee in cui è stata riconosciuta, oppure usi **Usa come immagine** sotto uno dei suoi volti.
- **Correggere gli errori.** Se una persona compare in più gruppi (per esempio uno di giorno e uno di notte con l’infrarosso), li unisca: ogni suo aspetto conta allora come quell’unica persona. Ogni persona conserva fino a 20 volti di riferimento, scelti per coprire i suoi diversi aspetti (le persone unite fino a 40), così ognuno viene riconosciuto. Nella pagina di una persona, selezioni dei volti per spostarli su qualcun altro, o li segni come **Non è questa persona**: tornano tra i volti non assegnati, dove può spostarli sulla persona giusta, e il raggruppamento non li assegnerà più a nessuno. I volti di riferimento di una persona escludono le copie dello stesso aspetto e i volti diversi da tutti gli altri suoi, così un volto assegnato per errore non fa corrispondere degli estranei. **Forse la stessa persona** suggerisce gruppi da unire.
- **Nomi sulle istantanee e sul video dal vivo.** Attivi **Nomi sulle istantanee** per mostrare chi è stato riconosciuto in ogni istantanea, e filtrare le istantanee per persona. Dal vivo, **Nomi** (accanto a In movimento, Fermo e Colore) etichetta le persone riconosciute sopra il loro volto.
- **Attività.** Nella pagina **Attività**, spunti delle persone in **Persone** per vedere solo quando e dove sono state viste. In **Scena**, **Mostra i loro percorsi** traccia i percorsi fatti sopra la mappa di calore. I percorsi e la mappa di calore restano anche quando le registrazioni non ci sono più, per tutta la durata dello storico delle attività.
- **Chi può vederlo.** L’autorizzazione **Faces.View** mostra persone, nomi, badge e la loro attività. **Faces.Edit** le nomina, le unisce, le sposta e le elimina. Per chi non ha Faces.View il server rimuove i nomi, invece di limitarsi a nasconderli. Dare nomi, unire ed eliminare viene registrato nel registro di controllo.
- **Quanto restano i volti.** I volti se ne vanno con le loro registrazioni. **Conserva i volti sconosciuti** conserva invece per quei giorni i volti delle persone a cui nessuno ha dato un nome (0 li conserva quanto le registrazioni). I volti di riferimento di una persona con nome restano finché non la elimina. Le miniature dei volti sono salvate nel database del server.
- **Maschere di privacy.** Un volto dentro un’area di privacy non viene mai conservato.

Il riconoscimento facciale produce dati biometrici. In molti luoghi (il GDPR nell’UE e nel Regno Unito, il BIPA dell’Illinois e altri) registrarli richiede una base giuridica, un’informativa o un consenso. Verifichi cosa vale nel suo caso prima di attivarlo, e tenga breve **Conserva i volti sconosciuti**.

## Modelli dei volti

Due modelli sono integrati e si scaricano dal server la prima volta che un registratore ne ha bisogno (il server ha bisogno di un accesso in uscita a Hugging Face una volta, oppure copi i file nella sua cartella `detection-models`):

- **yunet** trova i volti: YuNet di OpenCV (licenza MIT), circa 230 KB, abbastanza veloce su una CPU.
- **auraface** li riconosce: AuraFace v1 di fal (Apache 2.0), un modello in stile ArcFace con embedding di 512 valori, circa 260 MB.

Per usare modelli propri, metta i file `.onnx` in `models/faces` su ogni registratore, ciascuno accanto a un file `.json` con lo stesso nome, e scriva il nome del modello (il nome del file senza `.onnx`) in **Modelli dei volti**. Per buffalo_l di InsightFace si tratta di `det_10g.onnx` (un rilevatore) e `w600k_r50.onnx` (un modello di riconoscimento) dal suo `buffalo_l.zip`, con questi contenuti come `det_10g.json` e `w600k_r50.json`:

```json
{ "task": "face-detection", "decoder": "scrfd", "inputSize": 640 }
{ "task": "face-embedding", "embeddingModel": "buffalo_l-w600k_r50" }
```

I modelli preaddestrati di InsightFace sono concessi in licenza solo per la ricerca non commerciale, quindi LarisVMS non li scarica mai; verifichi prima che il Suo uso sia consentito.

Può cambiare il rilevatore e il modello di riconoscimento separatamente. Un nuovo rilevatore lascia invariati i volti di riferimento di tutti, quindi lo provi per primo. I volti di un modello di riconoscimento non possono essere confrontati con quelli di un altro. Quando salva un nuovo modello di riconoscimento, un registratore riconosce di nuovo con esso i volti di riferimento di ogni persona, così le persone vengono mantenute. **Ricalcola i volti di riferimento** lo riesegue a mano. I vecchi volti di riferimento restano, quindi tornare indietro non costa nulla. Appena arriva il primo volto dal nuovo modello, i volti non raggruppati vengono riconosciuti di nuovo con esso e raggruppati di nuovo, così volti che prima non corrispondevano a nessuno ora possono corrispondere. Non inviano avvisi sui volti.

## Backend esterno

**Servizio HTTP esterno** non esegue alcun modello sul nodo. Ogni fotogramma viene inviato a un server di inferenza che Lei gestisce, il quale restituisce i riquadri come JSON. Lo usi per modelli che LarisVMS non include, o per nodi senza GPU. Tracciamento, istantanee, timeline e sovrapposizione dal vivo funzionano allo stesso modo.

Il servizio deve esporre `POST /v1/detect`, `GET /v1/models` e `GET /healthz`. **Prova** verifica la connessione e carica l’elenco dei modelli. La **chiave API** viene inviata come token Bearer. **Trasporto**: JPEG funziona con qualsiasi servizio. Le modalità grezze YUV e BGRA evitano la codifica JPEG ma usano 4–10× la banda, e funzionano solo se il modello le annuncia.
