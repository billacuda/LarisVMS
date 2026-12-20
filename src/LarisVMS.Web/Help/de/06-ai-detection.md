# KI-Erkennung

Objekterkennung auf dem Knoten: Modelle, Hardware, Schwellenwerte, Schnappschüsse und das externe Backend.

Jeder Knoten kann auf seinen Kameras eine Objekterkennung in Echtzeit ausführen. Erkannte Objekte erhalten Live-Rahmen, eine farbige Markierung auf der Zeitleiste, ein Abzeichen auf der Live-Kachel und einen zugeschnittenen Schnappschuss. Eine Erkennung zählt für die Aufzeichnung im Modus „Bewegung“ auch als Bewegung. Die Erkennung läuft in einem eigenen Prozess, sodass ein Problem mit GPU oder Treiber nie die Aufzeichnung stoppt.

Aktivieren Sie sie pro Kamera mit **Diese Kamera auf Objekte überwachen**. Für eine genaue Erkennung sind nur **5–7 fps pro Kamera** nötig, begrenzen Sie daher die [Bildrate](#thresholds) auf diesen Wert, um die GPU-Last gering zu halten. Globale Standardwerte finden Sie unter **Einstellungen → KI-Erkennung**. Knoten und Kameras können die meisten davon überschreiben.

## Hardware

Ein Knotenpaket deckt jeden Rechner ab. Beim Start wählt der Vision-Dienst ein Backend für die Hardware, die er findet:

| Hardware | Windows | Linux | Benötigt auf dem Knoten |
|---|---|---|---|
| NVIDIA-GPU | CUDA (fällt auf DirectML zurück) | CUDA (fällt auf die CPU zurück) | CUDA 12 und cuDNN 9 (siehe die Anforderungen unten) |
| Intel-GPU | OpenVINO (fällt auf DirectML zurück) | OpenVINO (fällt auf die CPU zurück) | Ein aktueller Intel-Grafiktreiber; unter Linux die Compute Runtime von Intel (`intel-opencl-icd`) |
| AMD-GPU | DirectML | CPU | Ein aktueller GPU-Treiber |
| Keine GPU | CPU | CPU | Nichts |

Die Bearbeitungsseite des Knotens zeigt die erkannten Beschleuniger, und seine Einstellung **Beschleuniger** kann einen erzwingen. Modelle werden nie mitgeliefert. Ein Knoten bezieht die integrierten YOLOX-Modelle vom Server, und andere Modelle gehören auf dem Knoten in `C:\ProgramData\LarisVMS\models` (Windows) oder `/var/lib/larisvms/models` (Linux).

Debian 13 hat kein Paket `intel-opencl-icd`. Installieren Sie das aus den Veröffentlichungen von Intel, mit den Schritten auf deren Seite: [26.27.39122.11](https://github.com/intel/compute-runtime/releases/tag/26.27.39122.11) für Core der 11. Generation (Tiger Lake), Arc und neuer oder [24.35.30872.36](https://github.com/intel/compute-runtime/releases/tag/24.35.30872.36) für ältere Grafik. Das Docker-Image des Knotens enthält bereits beide.

NVIDIA-Anforderungen für das CUDA-Backend (ONNX Runtime 1.24, mit CUDA 12.8 gebaut):

| | Linux | Windows |
|---|---|---|
| NVIDIA-Treiber | 570.26 oder neuer | 570.65 oder neuer |
| CUDA | 12.8 oder ein neueres 12.x | 12.8 oder ein neueres 12.x |
| cuDNN | 9.x | 9.x |
| GPU | Turing (RTX-20-Serie, GTX-16-Serie) oder neuer; Pascal und Maxwell benötigen cuDNN 9.10.2 oder älter | ebenso |
| TensorRT (optional) | 10.x | 10.x |

Die Seite **Knoten** warnt, wenn der NVIDIA-Treiber eines Knotens zu alt für CUDA ist. Installieren Sie unter Linux CUDA und cuDNN aus dem apt- oder dnf-Repository von NVIDIA (`cuda-libraries-12-8` und `libcudnn9-cuda-12`); der Knoten findet sie über den Bibliothekspfad des Systems oder `/usr/local/cuda/lib64`. Die GPU-Beschleunigung unter Linux wurde noch nicht auf echter Hardware getestet.

## KI-Beschleunigermodule

Ein Knoten ohne große GPU kann die Objekterkennung stattdessen auf einem eigenen KI-Chip ausführen. **„Automatisch“ wählt nie einen aus**: Wählen Sie ihn in der Einstellung **Beschleuniger** des Knotens. Die Bearbeitungsseite des Knotens listet die gefundenen Module auf.

| Modul | Plattformen | Eingebautes Modell | Eigene Modelle | Auf dem Knoten installieren |
|---|---|---|---|---|
| **Intel NPU** (Core Ultra) | Windows, Linux | YOLOX, wie auf einer GPU | `.onnx` mit fester Eingabegröße | Der Intel-NPU-Treiber (Linux: `intel-npu-driver`, Kernel 6.3 oder neuer) |
| **Google Coral Edge TPU** (USB, PCIe, M.2) | Linux | SSDLite MobileDet (COCO, 320 px) | `*_edgetpu.tflite` | `libedgetpu1-std`; für PCIe/M.2 auch `gasket-dkms` |
| **Hailo-8 / Hailo-8L** | Linux | keines | `.hef`, für Ihren Chip kompiliert | HailoRT 4.20 und `hailort-pcie-driver` (aus der Developer Zone von Hailo) |
| **Rockchip NPU** (experimentell) | ARM64-Boards | keines | `.rknn` | `librknnrt`; braucht einen ARM64-Build des Knotens, den es noch nicht gibt |

- **Was wo läuft.** Auf einem Coral, Hailo oder einer Rockchip-NPU läuft nur die Objekterkennung auf dem Modul. Gesichter laufen auf der GPU, die der Knoten sonst nutzen würde, oder auf der CPU. Auf der Intel NPU laufen beide auf der NPU.
- **Eingebautes Modell.** Nur der Coral hat eines. Es wird beim ersten Mal wie YOLOX vom Server heruntergeladen, aus den Coral-Testdaten von Google.
- **Ein Modell für den Hailo.** Laden Sie eine HEF aus dem [Hailo Model Zoo](https://github.com/hailo-ai/hailo_model_zoo) herunter, kompiliert für Ihren Chip (Hailo-8 und 8L brauchen jeweils eine eigene) und Ihre HailoRT-Version. Legen Sie sie mit einer gleichnamigen `.json`-Begleitdatei in den Modellordner. Liegt dort nur eine, wird sie ohne Auswahl verwendet. Für YOLOv6n lautet `yolov6n.json` `{ "decoder": "HailoNms", "inputSize": 640, "labels": "coco80" }`. Prüfen Sie die Lizenz des Modells: Viele Modelle im Model Zoo stehen unter der GPL.
- **Nur ganze Bilder.** Diese Chips nehmen pro Aufruf ein Bild fester Größe, daher gilt die Anpassung **Slice** nicht: Sie verkleinern das ganze Bild mit Rändern.
- **Teilen.** Ein Modul bedient alle Kameras des Knotens, ein Bild nach dem anderen. Ein Coral schafft insgesamt etwa 100 Bilder pro Sekunde. Verlangen die Kameras mehr, werden Bilder verworfen statt verzögert, und das Protokoll des Knotens sagt das. Senken Sie die **Erkennungs-Bildrate** oder verschieben Sie Kameras auf einen anderen Knoten. Die Seite **Knoten** zeigt das Modul neben dem Knoten und wie lange Bilder darauf warten.
- **Eigene Modelle.** Legen Sie die Datei mit einer gleichnamigen `.json`-Begleitdatei in den Modellordner, wählen Sie dann **Eigenes Modell** und dort die Datei:

```json
{ "decoder": "TfLiteSsd", "inputSize": 320, "labels": "coco90" }
```

`decoder` ist `TfLiteSsd` (TFLite-Detection-Postprocessing: SSD, EfficientDet-Lite), `Yolo` (YOLOv8/11-Exporte), `HailoNms` (eine HEF mit NMS auf dem Chip) oder `RknnYolo` (rknn_model_zoo YOLOv8). `labels` ist `"coco80"`, `"coco90"` (die COCO-Zuordnung von TensorFlow mit 90 Plätzen), ein Array oder eine `labelsFile` im Modellordner. `channelOrder` ist `"RGB"` (Standard) oder `"BGR"`.

**In Docker** reichen Sie das Gerät durch (die Zeilen stehen in `compose.node.yml`): `/dev/apex_0` für einen Coral PCIe, das ganze `/dev/bus/usb` für einen Coral USB (er erscheint nach dem Laden seiner Firmware unter einer neuen Adresse), `/dev/hailo0` plus die HailoRT-Bibliothek des Hosts für einen Hailo oder `/dev/accel` für eine Intel NPU. Das Knoten-Image enthält die Coral-Laufzeit bereits. Bei den Linux-Paketen wird der Benutzer des Knotens den Gruppen hinzugefügt, die diese Geräte verwenden, und eine Regel für den Coral USB wird installiert.

Coral und Hailo wurden noch nicht auf echter Hardware getestet.

## Langsames Backend

Kann ein NVIDIA-Knoten CUDA nicht verwenden, fällt die KI-Erkennung auf DirectML (unter Linux auf die CPU) zurück, das um ein Vielfaches langsamer läuft. Es werden weniger Bilder analysiert, die GPU läuft heiß, und schnelle Objekte wie vorbeifahrende Autos können unerkannt bleiben. Die Seite **Knoten** zeigt dann neben dem Knoten **⚠️ KI auf DirectML** mit der Ursache an, und Super-Admins erhalten eine Benachrichtigung.

Die übliche Ursache ist ein fehlendes cuDNN oder ein NVIDIA-Treiber, der älter ist, als CUDA 12.8 ihn benötigt. Installieren Sie unter Windows auf dem Knoten das CUDA Toolkit 12.x und cuDNN 9.x für CUDA 12, über den cuDNN-Download von NVIDIA oder mit `pip install nvidia-cudnn-cu12`. Installieren Sie unter Linux `cuda-libraries-12-8` und `libcudnn9-cuda-12` aus dem Repository von NVIDIA. Der Knoten findet sie innerhalb von 10 Minuten (unter Windows kopiert er sie neben sein KI-Backend) und startet die Erkennung auf CUDA neu.

## Modellfamilien

Das Modell läuft einmal pro Knoten und bedient alle Kameras dieses Knotens, daher gelten die Modelleinstellungen pro Knoten, nicht pro Kamera.

- **Automatisch / YOLOX**: der Standard. Schnell, braucht kein Letterboxing und funktioniert gut auf leistungsschwachen und Nicht-NVIDIA-GPUs. **YOLOX-Größe** reicht von Nano (am schnellsten) bis X (am genauesten). Verwenden Sie Nano oder Tiny auf leistungsschwachen Rechnern und L oder X auf starken GPUs.
- **D-FINE**: experimentell. Die Ergebnisse können unvorhersehbar sein, und Objekte, die im Modus „Slice“ zwei Kacheln überspannen, können übersehen oder doppelt erfasst werden. **Gewichte**: Obj2Coco kennt 80 Objektarten (klein oder mittel), Obj365 kennt 365.
- **Eigenes Modell**: jedes `.onnx`-Modell, das im Modellordner des Knotens abgelegt wird. Siehe [Eigene Modelle](#custom-models).

Eine Änderung des Modells startet die Erkennung jeder Kamera neu.

## TensorRT

**D-FINE TensorRT** bewirkt nur etwas, wenn auf dem Knoten TensorRT aktiviert ist (`Vision:EnableTensorRt`) und das TensorRT-10.x-SDK installiert ist. **FP32** bringt eine sichere Beschleunigung. **FP16** ist am schnellsten; läuft die Engine einer Kamera bei FP16 über, wird sie automatisch bei FP32 neu erstellt. Der erste Start bei jeder Kameraauflösung braucht mehrere Minuten, um die Engine zu erstellen.

## Eigene Modelle

Legen Sie eine `.onnx`-Datei auf dem Knoten in `C:\ProgramData\LarisVMS\models` (Windows) oder `/var/lib/larisvms/models` (Linux) ab; unter Linux muss das Konto larisvms sie lesen können. Beschreiben die eigenen Metadaten des Modells seinen Decoder, seine Eingabegröße und seine Bezeichnungen, funktioniert es einfach. Andernfalls fügen Sie eine `.json`-Datei mit demselben Namen hinzu, die das Fehlende liefert. **Aktualisieren** listet jedes von den Knoten gefundene Modell auf und markiert Modelle mit unvollständigen Metadaten. Ein Modell mit Warnung kann ausgewählt werden, läuft aber erst, wenn die Warnung behoben ist.

## Seitenverhältnis-Anpassung

Wie das Bild einer Kamera in die quadratische Eingabe des Modells passt:

- **Letterbox** (Standard): behält die Proportionen und füllt mit schwarzen Balken auf.
- **Strecken**: staucht das Bild, um das Quadrat zu füllen, was Formen verzerrt.
- **Slice**: zerschneidet das Bild in überlappende Quadrate in voller Auflösung. Am besten für kleine oder weit entfernte Objekte auf Weitwinkelkameras, kostet bei einer 16:9-Kamera aber etwa den doppelten Aufwand. Es erfordert GPU-Vorverarbeitung und aktiviert diese automatisch. Auf einer Intel-GPU (OpenVINO) stattdessen **Letterbox** verwenden: Slice verarbeitet dort jede Kachel einzeln und braucht weit mehr CPU und GPU.

**GPU-Bildvorverarbeitung** verlagert die Farbumwandlung von der CPU auf die GPU, was bei Knoten mit vielen Kameras hilft.

## Schwellenwerte

- **Konfidenz**: die Mindestbewertung, ab der eine Erkennung zählt. Niedriger erfasst mehr Objekte, bringt aber Fehlerkennungen. Erhöhen Sie sie bei einer Kamera, die immer wieder etwas falsch erkennt.
- **IoU**: wie stark sich zwei Rahmen überlappen müssen, um als ein Objekt zusammengeführt zu werden.
- **Erkennungs-Stream**: „Neben“ ist leichter; „Haupt“ sieht mehr Details.
- **Ausrichtung**: Manche im Korridor montierte Kameras melden einen Querformat-Stream, senden aber Hochformat-Video. Stellen Sie bei diesen Kameras **Hochformat** ein, damit Erkennung und Schnappschüsse nicht gestaucht werden.
- **Maximale Erkennungs-Bildrate**: Bilder pro Sekunde und Kamera, die das Modell erreichen. **5–7 fps genügen für eine genaue Erkennung und Verfolgung.** Höhere Raten erhöhen die GPU-Last, ohne die Ergebnisse zu verbessern. 0 bedeutet keine Begrenzung.

## Schnappschüsse

Jedes verfolgte Objekt erhält einen Schnappschuss, zugeschnitten aus seinem besten Bild.

- **Ruhezeit-Limit**: wie lange ein Objekt unsichtbar sein darf, bevor sein Schnappschuss geschlossen wird.
- **Ruhende Objekte melden**: meldet auch Objekte, die vorhanden sind, sich aber nicht bewegen, etwa ein geparktes Auto.
- **Genauigkeit der Schnappschuss-Bewegung**: schließt einen Schnappschuss kurz nachdem sein Objekt das Bild verlässt, damit ein späteres Objekt derselben Art nicht darin aufgeht. **Toleranz beim Verlassen** ist die Wartezeit. Ist sie zu kurz, wird ein Objekt, das kurz innehält, in zwei Schnappschüsse geteilt.
- **Zuschnittrand für Schnappschüsse**: zusätzlicher Platz um das Objekt, als Prozentsatz seines Rahmens.

Mehrere Objekte derselben Art in einem Schnappschuss erscheinen als Anzahl (×2). Jedes wird außerdem einzeln mit eigenen Farben und eigener Geschwindigkeit aufbewahrt.

## Objektfarben

Die Farbe jedes verfolgten Objekts wird aus seinem deutlichsten Bild gelesen: eine Farbe für Fahrzeuge, Tiere und andere Objekte sowie Farben für Oberteil und Hose bei Personen. Schnappschüsse zeigen für jede ein in dieser Farbe gemaltes Abzeichen, und die Abschnitte **Farbe**, **Oberteil** und **Hose** im Filter der Schnappschüsse beschränken die Ergebnisse auf die angekreuzten Farben. Auch Erkennungsalarme können nach Farbe filtern.

Farben stammen aus dem Bild, nicht aus dem Modell, funktionieren also mit jedem Detektor. Die Farben knapp außerhalb des Rahmens werden ebenfalls erfasst und beiseitegelegt, damit nicht der Rasen um einen Hund oder die Straße um ein Auto gewinnt. Es bleiben bestmögliche Schätzungen: Unruhige Szenen, überlappende Objekte und die Beleuchtung können alle zu einer falschen Farbe führen. Die Beleuchtung wirkt am stärksten: Schatten, Scheinwerfer und Weißabgleich verschieben Farben, und ein hellgraues Auto kann als silbern oder weiß erscheinen. Solange eine Kamera im Schwarzweiß-Nachtmodus (IR) ist, werden keine Farben erfasst. Deaktivieren Sie dies mit **Objektfarben** unter **Einstellungen → KI-Erkennung**.

## Geschwindigkeitsmessungen

Eine Geschwindigkeitsmessung misst die Zeit von Objekten zwischen zwei Linien quer über einer Straße. Klicken Sie auf der Seite **Geschwindigkeitsmessungen** der Kamera (über **Kameras → Bearbeiten**) auf **Neue Geschwindigkeitsmessung**, klicken Sie auf die beiden Enden von Linie **A**, dann auf die beiden Enden von Linie **B**, und geben Sie den tatsächlichen Abstand zwischen den Linien ein, entlang der Straße gemessen. Jedes verfolgte Objekt, das beide Linien überquert, erhält eine Geschwindigkeit, die auf seinem Live-Rahmen und seinem Schnappschuss angezeigt wird. **Richtung** misst standardmäßig beide Richtungen; wählen Sie **Nur A nach B** oder **Nur B nach A**, um eine Spur einer Straße mit Gegenverkehr zu messen. **Geschwindigkeitseinheiten** (km/h oder mph) finden Sie unter **Einstellungen → KI-Erkennung**.

Ein Objekt, das eine Messung erfasst, wird als bewegt aufgezeichnet, auch wenn es sonst stillzustehen scheint, etwa ein Fahrzeug, das direkt auf die Kamera zufährt. Die Messung verwendet die untere Mitte jedes Rahmens, wo das Objekt den Boden berührt, zeichnen Sie die Linien also auf die Straßenoberfläche. Für eine gute Messung:

- Zeichnen Sie die Linien quer zur Fahrtrichtung, auf ebenem Boden und so weit auseinander, wie die Ansicht erlaubt, solange die Objekte deutlich im Bild bleiben.
- Messen Sie den Abstand sorgfältig: schreiten Sie ihn ab oder verwenden Sie das Messwerkzeug einer Karte.
- Prüfen Sie es einmal mit einem Fahrzeug, das mit bekannter Geschwindigkeit vorbeifährt, und passen Sie den Abstand an, wenn der Messwert abweicht.

Messwerte sind Schätzungen. Die Erkennungs-Bildrate der Kamera begrenzt, wie genau ein Überqueren gemessen wird, daher sind kurze Messstrecken und schnelle Fahrzeuge am ungenauesten. Das Speichern einer Messung startet die KI-Erkennung der Kamera neu.

Eine Messung kann ein **Geschwindigkeitslimit** haben (optional). Geschwindigkeiten darüber werden rot angezeigt und in der Geschwindigkeits-Heatmap gesondert gezählt.

Gemessene Geschwindigkeiten erscheinen an mehreren Stellen:

- **Live-Ansicht**: auf dem Rahmen jedes Objekts, solange es im Bild ist.
- **Schnappschüsse**: ein ⏱-Abzeichen auf der Karte und ein Filter **Geschwindigkeit** („mindestens“) in der Filterliste.
- **Wiedergabe**: eine Markierung auf der Zeitleiste bei jeder Messung (rot bei Überschreitung des Limits; Details beim Darüberfahren) und ein Abzeichen über dem Video, solange das Objekt im Bild ist.
- **Dashboard**: Das Widget **Geschwindigkeitsprotokoll** zeigt die neuesten Messungen. Klicken Sie auf seinen Titel für das vollständige Protokoll mit Sortierung, Filterung und CSV-Download.
- **Aktivität**: Wechseln Sie zu **Geschwindigkeiten** für eine Heatmap der Durchschnittsgeschwindigkeit, Höchstgeschwindigkeit, Anzahl über dem Limit oder Anzahl gemessen, nach Tag und Stunde. Der Verlauf wird so lange aufbewahrt wie der Aktivitätsverlauf, weit über das Ende der Aufnahmen hinaus.
- **Alarme**: eine Regel „Geschwindigkeit über einem Limit“.

## Bewegung

Schnappschüsse, Alarme und die Live-Rahmen „Bewegt“ zählen nur Objekte, die irgendwohin unterwegs sind. Der Rahmen eines Detektors wackelt von Bild zu Bild ein wenig, selbst bei einem geparkten Auto, daher genügen ein paar Pixel Änderung nicht. **Bewegungserkennung** unter **Einstellungen → KI-Erkennung**, oder pro Kamera unter **Kameras → Bearbeiten**, bestimmt, wie das beurteilt wird.

**Standard** (der Vorgabewert) betrachtet die Form des jüngsten Weges jedes Objekts:

- Alles, was sich gleichmäßig in eine Richtung bewegt, zählt innerhalb weniger Bilder (etwa eine halbe Sekunde bei 7 fps), sei es ein Auto, das in unter einer Sekunde durchs Bild fährt, oder ein Lkw, der aus einer Einfahrt fährt. Die Schritte jedes Objekts werden mit dem Wackeln seines eigenen Rahmens verglichen, sodass ein großes Objekt nicht weiter wandern muss als ein kleines.
- Etwas, das langsamer kriecht, als sein Rahmen wackelt, einen Bruchteil eines Schritttempos, zählt, sobald sein Weg ein paar Sekunden lang einer gleichmäßigen Linie gefolgt ist. Wackeln geht hin und her und bildet daher nie eine Linie.
- Wie weit ein Objekt kommen muss, wächst mit seiner Größe, aber langsamer als die Größe selbst. Ein großer Lkw muss nicht erst die halbe eigene Länge zurücklegen.
- Ein Objekt, das am Bildrand hereinkommt oder hinter einem Pfosten oder Baum hervortritt, wird anhand der sichtbaren Seite seines Rahmens beurteilt.
- Ein Objekt, das direkt auf die Kamera zu- oder von ihr wegfährt, zählt, sobald es größer oder kleiner wird.
- Der Rahmen eines geparkten Autos, der sich ändert, wenn jemand davor vorbeigeht, zählt nicht.

**Bewegungsempfindlichkeit** (nur Standard) ist standardmäßig **Normal**. **Hoch** erkennt Bewegung früher, und **Niedrig** ignoriert mehr Wackeln. Senken Sie sie bei einer Kamera, auf der ein geparktes Auto oder ein schwankender Busch als bewegt gemeldet wird, und erhöhen Sie sie, wo langsame Objekte übersehen werden.

Ein Rahmen, der nur seine Form ändert, etwa der einer Topfpflanze, wenn der Detektor einmal die Blätter einbezieht und einmal nicht, oder der eines geparkten Autos, wenn etwas davor vorbeigeht, zählt nicht. Bewegung muss sich über die Bilder aufbauen, nicht in einem Sprung geschehen.

**Klassisch** ist die frühere Regel: Ein Objekt zählt, sobald sich sein Mittelpunkt innerhalb von 2 Sekunden um die halbe Größe seines Rahmens bewegt hat. Verwenden Sie sie, wenn „Standard“ sich auf einer Kamera falsch verhält.

Ein Objekt, das sich bewegte und hinter einem Baum, einem Pfosten oder einem geparkten Auto aus dem Blick gerät, bleibt dasselbe Objekt, wenn es innerhalb von etwa 30 analysierten Bildern (rund 5 Sekunden bei 6 fps) weiter auf derselben Linie wieder hervorkommt, wird also einmal gezählt und behält einen Weg. Es muss außerdem dieselbe Art von Objekt und von ähnlicher Größe sein, und seine Farbe muss übereinstimmen, wenn beide bestimmt werden können. Etwas, das in eine andere Richtung oder erst später wieder hervorkommt, ist ein neues Objekt.

## Bewegte Objekte

Der Weg jedes bewegten Objekts durch das Bild wird mit seinem Ereignis aufbewahrt, für die Heatmap **Szene** auf der Seite „Aktivität“.

**Bewegte Objekte** unter **Einstellungen → KI-Erkennung** wählt, welche Arten von Objekten als bewegt gelten können. Standardmäßig sind das **Personen**, **Fahrzeuge** und **Tiere**. Alles andere wird weiterhin erkannt und erscheint mit aktiviertem **Ruhend** als ruhender Rahmen, zählt aber nie als bewegt und kann daher keinen Schnappschuss und keinen Alarm auslösen. Nehmen Sie andere Objekte einzeln in die Liste **Andere Objekte** auf: Ein geliefertes Paket erscheint meist als Koffer, Rucksack oder Handtasche. Geben Sie bei einem eigenen Modell dessen eigene Objektnamen durch Kommas getrennt ein.

## Ignorierte Objekte

**Ignorierte Objekte** unter **Einstellungen → KI-Erkennung** schaltet Objektarten vollständig ab. Sie werden verworfen, sobald das Modell sie meldet, erhalten also nie einen Rahmen, einen Schnappschuss, ein Ereignis oder einen Alarm. Verwenden Sie dies für Dinge, die das Modell auf Ihren Kameras immer wieder falsch erkennt, etwa eine Terrasse, die es für ein Flugzeug hält. Kreuzen Sie ganze Kategorien (**Personen**, **Fahrzeuge**, **Tiere** und **Andere Objekte**) oder einzelne Objekte aus der Liste an. Die Schreibweise beider Modelle passt, daher ignoriert **airplane** auch **aeroplane**. Geben Sie bei einem eigenen Modell dessen eigene Objektnamen durch Kommas getrennt ein.

Die Seite **Bearbeiten** einer Kamera kann statt der globalen Liste eine eigene wählen: Wählen Sie unter **Ignorierte Objekte** **Für diese Kamera auswählen**. Wenn Sie dort nichts auswählen, erkennt diese Kamera alles, auch was die globale Liste ignoriert. Das Speichern startet die Erkennung dieser Kamera neu, was nur die Verfolgung zurücksetzt.

## Zittern

Die **Zitterschwelle** ist die kleinste Bewegung in Pixeln, die überhaupt zählt, unabhängig von der Größe des Objekts. Im Modus „Klassisch“ glättet die **Zitterunterdrückung für stehende Objekte** das Wackeln eines weit entfernten geparkten Fahrzeugs; sie kann aber auch ein tatsächlich langsam bewegtes Objekt als ruhend festhalten und ist daher standardmäßig aus. Für „Standard“ gilt sie nicht, da es das Wackeln selbst behandelt.

## Gesichter

Die Gesichtserkennung sucht das Gesicht jeder verfolgten Person und erkennt die Personen, die Sie benannt haben. Sie ist standardmäßig aus: Schalten Sie sie unter **Einstellungen → KI-Erkennung → Gesichter** ein oder für eine Kamera mit **Gesichtserkennung** auf ihrer **Bearbeiten**-Seite. Sie läuft nur bei Kameras mit eingeschalteter KI-Erkennung, weil sie Gesichter an den Personen sucht, die diese Erkennung verfolgt.

- **Ein Gesicht pro Durchgang.** Solange eine Person verfolgt wird, wird ihr Gesicht einige Male pro Sekunde betrachtet, und nur der beste Blick wird behalten: der größte, schärfste und am meisten von vorn. Wer hinter einem Baum verschwindet und auf demselben Weg wieder herauskommt, bleibt eine Person mit einem Gesicht statt eines Haufens fast gleicher Gesichter.
- **Schnappschüsse zeigen das Gesicht.** Sobald ein klares Gesicht gesehen wird, wird der Schnappschuss der Person aus diesem Bild in voller Auflösung aufgenommen, und eine spätere Aufnahme ihres Rückens ersetzt ihn nicht mehr. Nur ein besserer Blick tut das: Ein erkanntes Gesicht schlägt ein unbekanntes, danach gewinnt das schärfere, mehr von vorn gesehene Gesicht.
- **Volle Auflösung.** Die Erkennungsbilder sind nur etwa 640 Pixel breit, zu klein für ein Gesicht in mehr als ein paar Metern Entfernung. Eine Kamera mit eingeschalteten Gesichtern nimmt deshalb zusätzlich einige Male pro Sekunde Bilder in voller Auflösung aus demselben Stream, nur für Gesichter. Sie werden aus derselben Dekodierung wie die Erkennung abgezweigt, sodass der Stream trotzdem nur einmal dekodiert wird. Gesichter brauchen Pixel: Am besten funktioniert der **Haupt**-Stream oder ein Sub-Stream mit mindestens 720p (**Erkennungs-Stream** auf der **Bearbeiten**-Seite der Kamera).
- **Nur klare Gesichter werden behalten.** Ein Gesicht, das zu klein, zu unscharf oder zu seitlich ist, um jemanden daran zu erkennen, wird ignoriert: Es wird weder gespeichert noch erkannt noch für einen Schnappschuss verwendet. Zwei Einstellungen unter **Einstellungen → KI-Erkennung → Gesichter** legen die Grenze für alle Kameras fest. **Kleinstes behaltenes Gesicht** ist 40 bis 120 Pixel hoch (standardmäßig 40). **Mindestklarheit der Gesichter** (standardmäßig 35 %) gewichtet Schärfe, wie sehr das Gesicht von vorn zu sehen ist, seine Größe und wie sicher sich der Detektor war. Fahren Sie auf den **Personen**-Seiten mit der Maus über ein Gesicht, um seine Klarheit zu sehen. Erscheinen noch unklare Gesichter, erhöhen Sie den Wert; fehlen klare, senken Sie ihn. Gesichter brauchen Merkmale, die wie ein Gesicht angeordnet sind (Augen über der Nase, die Nase über dem Mund), sodass ein Hinter- oder Oberkopf nicht dafür gehalten wird, und standardmäßig eine **Konfidenz der Gesichtserkennung** von 75 %. **Unklare Gesichter entfernen** auf der Seite **Personen** löscht gespeicherte Gesichter unter der aktuellen Erkennungskonfidenz, auch von Hand zugeordnete, und Gesichter unter der aktuellen Klarheit, außer von Hand zugeordneten und gewählten Bildern.
- **Gruppieren.** Ähnliche Gesichter werden automatisch zu Personen gruppiert, so wie es Foto-Apps tun. Eine Gruppe entsteht, sobald drei ähnliche Gesichter gefunden sind (**Gesichter für eine neue Gruppe**), und **Gruppierungsabstand** legt fest, wie ähnlich sie sein müssen.
- **Benennen.** Die Seite **Personen** zeigt jede Gruppe. Geben Sie einer einen Namen, und diese Person wird ab dann an jeder Kamera erkannt: live, in Schnappschüssen, auf der Seite „Aktivität“ und in Alarmen. Jeder Name gehört zu einer Person: Stellt sich eine Gruppe als jemand heraus, der schon benannt ist, führen Sie sie mit ihm zusammen, statt ihr denselben Namen zu geben. **Person aus einem Foto hinzufügen** benennt jemanden, bevor er jemals an einer Kamera vorbeigeht. Um das Bild einer Person zu ändern, öffnen Sie auf ihrer Seite **Bild aus einem Schnappschuss ändern** und wählen einen der Schnappschüsse, auf denen sie erkannt wurde, oder verwenden **Als Bild verwenden** unter einem ihrer Gesichter.
- **Fehler korrigieren.** Erscheint eine Person als mehrere Gruppen (etwa eine bei Tag und eine nachts unter Infrarot), führen Sie sie zusammen: Jedes ihrer Aussehen zählt dann als diese eine Person. Jede Person behält bis zu 20 Referenzgesichter, so gewählt, dass sie ihre verschiedenen Aussehen abdecken (zusammengeführte Personen bis zu 40), damit jedes davon erkannt wird. Haken Sie auf der Seite einer Person Gesichter an, um sie jemand anderem zuzuordnen, oder markieren Sie sie mit **Nicht diese Person**: Sie kommen zurück zu den nicht zugeordneten Gesichtern, wo Sie sie der richtigen Person zuordnen können, und die Gruppierung ordnet sie niemandem mehr zu. Die Referenzgesichter einer Person lassen Kopien desselben Blicks und Gesichter aus, die keinem ihrer anderen ähneln, damit ein falsch zugeordnetes Gesicht nicht Fremde zu ihr passen lässt. **Möglicherweise dieselbe Person** schlägt Gruppen zum Zusammenführen vor.
- **Namen auf Schnappschüssen und Live-Video.** Schalten Sie **Namen auf Schnappschüssen** ein, um auf jedem Schnappschuss zu zeigen, wer erkannt wurde, und um Schnappschüsse nach Person zu filtern. In der Live-Ansicht beschriftet **Namen** (neben „Bewegt“, „Ruhend“ und „Farbe“) erkannte Personen über ihrem Gesicht.
- **Aktivität.** Haken Sie auf der Seite **Aktivität** unter **Personen** Personen an, um nur zu sehen, wann und wo sie gesehen wurden. Bei **Szene** zeichnet **Ihre Wege anzeigen** die gegangenen Wege über die Heatmap. Die Wege und die Heatmap bleiben erhalten, wenn die Aufnahmen gelöscht sind, so lange wie der Aktivitätsverlauf.
- **Wer es sehen kann.** Die Berechtigung **Faces.View** zeigt Personen, Namen, Badges und ihre Aktivität. **Faces.Edit** benennt, führt zusammen, verschiebt und löscht sie. Für alle ohne Faces.View entfernt der Server die Namen, statt sie nur auszublenden. Benennen, Zusammenführen und Löschen werden im Audit-Protokoll festgehalten.
- **Wie lange Gesichter bleiben.** Gesichter gehen mit ihren Aufnahmen. **Unbekannte Gesichter aufbewahren** bewahrt die Gesichter von Personen, die niemand benannt hat, stattdessen so viele Tage auf (0 bewahrt sie so lange wie die Aufnahmen). Die Referenzgesichter einer benannten Person bleiben, bis Sie die Person löschen. Gesichtsbilder werden in der Datenbank des Servers gespeichert.
- **Privatsphärenmasken.** Ein Gesicht in einem Privatsphärenbereich wird nie behalten.

Gesichtserkennung erzeugt biometrische Daten. Vielerorts (die DSGVO in der EU und im Vereinigten Königreich, Illinois' BIPA und andere) braucht ihre Aufzeichnung eine Rechtsgrundlage, einen Hinweis oder eine Einwilligung. Prüfen Sie, was für Sie gilt, bevor Sie sie einschalten, und halten Sie **Unbekannte Gesichter aufbewahren** kurz.

## Gesichtsmodelle

Zwei Modelle sind eingebaut und werden beim ersten Bedarf eines Rekorders vom Server heruntergeladen (der Server braucht dafür einmal ausgehenden Zugriff auf Hugging Face, oder kopieren Sie die Dateien in seinen Ordner `detection-models`):

- **yunet** findet Gesichter: OpenCVs YuNet (MIT-Lizenz), etwa 230 KB, schnell genug auf einer CPU.
- **auraface** erkennt sie: fal's AuraFace v1 (Apache 2.0), ein Modell im ArcFace-Stil mit Embeddings aus 512 Werten, etwa 260 MB.

Für eigene Modelle legen Sie die `.onnx`-Dateien auf jedem Rekorder in `models/faces` ab, jede neben einer gleichnamigen `.json`-Datei, und geben unter **Gesichtsmodelle** den Namen des Modells ein (den Dateinamen ohne `.onnx`). Für InsightFace buffalo_l sind das `det_10g.onnx` (ein Detektor) und `w600k_r50.onnx` (eine Gesichtserkennung) aus seiner `buffalo_l.zip`, mit diesen Inhalten als `det_10g.json` und `w600k_r50.json`:

```json
{ "task": "face-detection", "decoder": "scrfd", "inputSize": 640 }
{ "task": "face-embedding", "embeddingModel": "buffalo_l-w600k_r50" }
```

Die vortrainierten Modelle von InsightFace sind nur für nicht-kommerzielle Forschung lizenziert, daher lädt LarisVMS sie nie herunter; prüfen Sie zuerst, ob Ihre Nutzung erlaubt ist.

Detektor und Gesichtserkennung lassen sich getrennt wechseln. Ein neuer Detektor lässt die Referenzgesichter aller Personen, wie sie sind, probieren Sie ihn also zuerst. Gesichter aus einer Gesichtserkennung lassen sich nicht mit denen einer anderen vergleichen. Wenn Sie eine neue Gesichtserkennung speichern, erkennt ein Rekorder die Referenzgesichter jeder Person damit erneut, sodass die Personen erhalten bleiben. **Referenzgesichter neu einbetten** führt das von Hand erneut aus. Die alten Referenzgesichter bleiben, ein Zurückwechseln kostet also nichts. Sobald das erste Gesicht aus der neuen Gesichtserkennung eintrifft, werden die nicht gruppierten Gesichter damit erneut erkannt und neu gruppiert, sodass Gesichter, die vorher niemandem entsprachen, jetzt passen können. Sie lösen keine Gesichtsalarme aus.

## Externes Backend

**Externer HTTP-Dienst** führt kein Modell auf dem Knoten aus. Jedes Bild wird an einen von Ihnen betriebenen Inferenzserver gesendet, der Rahmen als JSON zurückgibt. Verwenden Sie ihn für Modelle, die LarisVMS nicht mitliefert, oder für Knoten ohne GPU. Verfolgung, Schnappschüsse, Zeitleiste und Live-Überlagerung funktionieren genauso.

Der Dienst muss `POST /v1/detect`, `GET /v1/models` und `GET /healthz` bereitstellen. **Testen** prüft die Verbindung und lädt die Modellliste. Der **API-Schlüssel** wird als Bearer-Token gesendet. **Übertragung**: JPEG funktioniert mit jedem Dienst. Die Rohmodi YUV und BGRA überspringen die JPEG-Kodierung, benötigen aber die 4- bis 10-fache Bandbreite und funktionieren nur, wenn das Modell sie ankündigt.
