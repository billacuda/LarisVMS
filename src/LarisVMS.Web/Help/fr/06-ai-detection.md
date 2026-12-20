# Détection IA

Détection d’objets sur le nœud : modèles, matériel, seuils, instantanés et moteur externe.

Chaque nœud peut exécuter une détection d’objets en temps réel sur ses caméras. Les objets détectés reçoivent des cadres englobants en direct, une marque colorée sur la chronologie, un badge sur la tuile en direct et un instantané recadré. Une détection compte aussi comme du mouvement pour l’enregistrement en mode Mouvement. La détection s’exécute dans un processus séparé, donc un problème de GPU ou de pilote n’arrête jamais l’enregistrement.

Activez-la par caméra avec **Surveiller les objets sur cette caméra**. Seuls **5 à 7 ips par caméra** sont nécessaires pour une détection précise ; plafonnez donc la [fréquence d’images](#thresholds) à ce niveau pour limiter la charge du GPU. Les valeurs par défaut globales se trouvent sous **Paramètres → Détection IA**. Les nœuds et les caméras peuvent en remplacer la plupart.

## Matériel

Un seul paquet de nœud couvre toutes les machines. Au démarrage, le service de vision choisit un moteur adapté au matériel qu’il trouve :

| Matériel | Windows | Linux | Requis sur le nœud |
|---|---|---|---|
| GPU NVIDIA | CUDA (repasse à DirectML) | CUDA (repasse au CPU) | CUDA 12 et cuDNN 9 (voir les prérequis ci-dessous) |
| GPU Intel | OpenVINO (repasse à DirectML) | OpenVINO (repasse au CPU) | Un pilote graphique Intel à jour ; sous Linux, le compute runtime d’Intel (`intel-opencl-icd`) |
| GPU AMD | DirectML | CPU | Un pilote de GPU à jour |
| Pas de GPU | CPU | CPU | Rien |

La page de modification du nœud affiche les accélérateurs détectés, et son paramètre **Accélérateur** peut en imposer un. Les modèles ne sont jamais fournis avec le logiciel. Un nœud récupère les modèles YOLOX intégrés depuis le serveur, et les autres modèles vont dans `C:\ProgramData\LarisVMS\models` (Windows) ou `/var/lib/larisvms/models` (Linux) sur le nœud.

Debian 13 n’a pas de paquet `intel-opencl-icd`. Installez celui des versions publiées par Intel, en suivant les étapes de leur page : [26.27.39122.11](https://github.com/intel/compute-runtime/releases/tag/26.27.39122.11) pour les Core de 11e génération (Tiger Lake), Arc et plus récents, ou [24.35.30872.36](https://github.com/intel/compute-runtime/releases/tag/24.35.30872.36) pour les puces graphiques plus anciennes. L’image Docker du nœud contient déjà les deux.

Prérequis NVIDIA pour le moteur CUDA (ONNX Runtime 1.24, compilé avec CUDA 12.8) :

| | Linux | Windows |
|---|---|---|
| Pilote NVIDIA | 570.26 ou plus récent | 570.65 ou plus récent |
| CUDA | 12.8 ou un 12.x plus récent | 12.8 ou un 12.x plus récent |
| cuDNN | 9.x | 9.x |
| GPU | Turing (série RTX 20, série GTX 16) ou plus récent ; Pascal et Maxwell nécessitent cuDNN 9.10.2 ou antérieur | idem |
| TensorRT (facultatif) | 10.x | 10.x |

La page **Nœuds** avertit lorsque le pilote NVIDIA d’un nœud est trop ancien pour CUDA. Sous Linux, installez CUDA et cuDNN depuis le dépôt apt ou dnf de NVIDIA (`cuda-libraries-12-8` et `libcudnn9-cuda-12`) ; le nœud les trouve par le chemin des bibliothèques du système ou dans `/usr/local/cuda/lib64`. L’accélération GPU sous Linux n’a pas encore été testée sur du matériel réel.

## Modules accélérateurs d’IA

Un nœud sans gros GPU peut exécuter la détection d’objets sur une puce d’IA dédiée. **Le mode automatique n’en choisit jamais** : choisissez-la dans le paramètre **Accélérateur** du nœud. La page de modification du nœud liste les modules qu’il a trouvés.

| Module | Plateformes | Modèle intégré | Vos propres modèles | À installer sur le nœud |
|---|---|---|---|---|
| **Intel NPU** (Core Ultra) | Windows, Linux | YOLOX, comme sur un GPU | `.onnx` à taille d’entrée fixe | Le pilote Intel NPU (Linux : `intel-npu-driver`, noyau 6.3 ou plus récent) |
| **Google Coral Edge TPU** (USB, PCIe, M.2) | Linux | SSDLite MobileDet (COCO, 320 px) | `*_edgetpu.tflite` | `libedgetpu1-std` ; pour PCIe/M.2, aussi `gasket-dkms` |
| **Hailo-8 / Hailo-8L** | Linux | aucun | `.hef` compilé pour votre puce | HailoRT 4.20 et `hailort-pcie-driver` (depuis la zone développeurs de Hailo) |
| **Rockchip NPU** (expérimental) | Cartes ARM64 | aucun | `.rknn` | `librknnrt` ; nécessite un build ARM64 du nœud, qui n’existe pas encore |

- **Ce qui s’exécute où.** Sur un Coral, un Hailo ou un NPU Rockchip, seule la détection d’objets s’exécute sur le module. Les visages s’exécutent sur le GPU que le nœud utiliserait sinon, ou sur le CPU. Sur l’Intel NPU, les deux s’exécutent sur le NPU.
- **Modèle intégré.** Seul le Coral en a un. Il est téléchargé depuis le serveur la première fois, comme YOLOX, à partir des données de test Coral de Google.
- **Un modèle pour le Hailo.** Téléchargez un HEF depuis le [Hailo Model Zoo](https://github.com/hailo-ai/hailo_model_zoo), compilé pour votre puce (le Hailo-8 et le 8L ont chacun besoin du leur) et votre version de HailoRT. Placez-le dans le dossier des modèles avec un fichier `.json` associé du même nom. S’il est le seul, il est utilisé sans le choisir. Pour YOLOv6n, `yolov6n.json` contient `{ "decoder": "HailoNms", "inputSize": 640, "labels": "coco80" }`. Vérifiez la licence du modèle : de nombreux modèles du Model Zoo sont sous GPL.
- **Images entières uniquement.** Ces puces prennent une image de taille fixe par appel, donc l’ajustement **Tranche** ne s’applique pas : elles réduisent l’image entière avec des bandes.
- **Partage.** Un module sert toutes les caméras du nœud, une image à la fois. Un Coral traite environ 100 images par seconde au total. Quand les caméras en demandent plus, des images sont abandonnées plutôt que retardées, et le journal du nœud l’indique. Baissez la **fréquence d’images de détection** ou déplacez des caméras vers un autre nœud. La page **Nœuds** affiche le module à côté du nœud, avec le temps d’attente des images.
- **Vos propres modèles.** Placez le fichier dans le dossier des modèles avec un fichier `.json` associé du même nom, puis choisissez **Modèle personnalisé** et sélectionnez-le :

```json
{ "decoder": "TfLiteSsd", "inputSize": 320, "labels": "coco90" }
```

`decoder` vaut `TfLiteSsd` (post-traitement de détection TFLite : SSD, EfficientDet-Lite), `Yolo` (exports YOLOv8/11), `HailoNms` (un HEF avec le NMS sur la puce) ou `RknnYolo` (YOLOv8 de rknn_model_zoo). `labels` vaut `"coco80"`, `"coco90"` (la table COCO à 90 entrées de TensorFlow), un tableau ou un `labelsFile` dans le dossier des modèles. `channelOrder` vaut `"RGB"` (par défaut) ou `"BGR"`.

**Dans Docker**, transmettez le périphérique au conteneur (les lignes sont dans `compose.node.yml`) : `/dev/apex_0` pour un Coral PCIe, tout `/dev/bus/usb` pour un Coral USB (il réapparaît à une nouvelle adresse une fois son firmware chargé), `/dev/hailo0` plus la bibliothèque HailoRT de l’hôte pour un Hailo, ou `/dev/accel` pour un Intel NPU. L’image du nœud contient déjà l’environnement d’exécution Coral. Avec les paquets Linux, l’utilisateur du nœud est ajouté aux groupes qu’utilisent ces périphériques, et une règle pour le Coral USB est installée.

La prise en charge du Coral et du Hailo n’a pas encore été testée sur du vrai matériel.

## Moteur lent

Si un nœud NVIDIA ne peut pas utiliser CUDA, la détection IA repasse à DirectML (au CPU sous Linux), qui s’exécute plusieurs fois plus lentement. Moins d’images sont analysées, le GPU chauffe, et des objets rapides comme des voitures qui passent peuvent ne pas être détectés. La page **Nœuds** affiche alors **⚠️ IA sur DirectML** à côté du nœud, avec la raison, et les super administrateurs reçoivent une notification.

La cause habituelle est un cuDNN manquant, ou un pilote NVIDIA plus ancien que ce qu’exige CUDA 12.8. Sous Windows, installez le CUDA Toolkit 12.x et cuDNN 9.x pour CUDA 12 sur le nœud, depuis le téléchargement cuDNN de NVIDIA ou avec `pip install nvidia-cudnn-cu12`. Sous Linux, installez `cuda-libraries-12-8` et `libcudnn9-cuda-12` depuis le dépôt de NVIDIA. Le nœud les trouve dans les 10 minutes (sous Windows, il les copie à côté de son moteur d’IA) et redémarre la détection sur CUDA.

## Familles de modèles

Le modèle s’exécute une fois par nœud et dessert toutes les caméras de ce nœud ; les paramètres du modèle sont donc par nœud, pas par caméra.

- **Auto / YOLOX** : la valeur par défaut. Rapide, ne nécessite pas de bandes noires, et fonctionne bien sur les GPU peu puissants et non NVIDIA. **Taille YOLOX** va de Nano (le plus rapide) à X (le plus précis). Utilisez Nano ou Tiny sur les machines peu puissantes et L ou X sur les GPU puissants.
- **D-FINE** : expérimental. Les résultats peuvent être imprévisibles, et les objets à cheval sur deux tuiles en mode Tranche peuvent être manqués ou dupliqués. **Poids** : Obj2Coco connaît 80 types d’objets (petit ou moyen), et Obj365 en connaît 365.
- **Personnalisé** : n’importe quel modèle `.onnx` déposé dans le dossier des modèles du nœud. Voir [Modèles personnalisés](#custom-models).

Changer de modèle redémarre la détection de chaque caméra.

## TensorRT

**D-FINE TensorRT** n’a d’effet que si le nœud a TensorRT activé (`Vision:EnableTensorRt`) et le SDK TensorRT 10.x installé. **FP32** apporte une accélération sûre. **FP16** est le plus rapide ; si le moteur d’une caméra déborde en FP16, il se reconstruit automatiquement en FP32. Le premier démarrage à chaque résolution de caméra prend plusieurs minutes pour construire le moteur.

## Modèles personnalisés

Déposez un fichier `.onnx` dans `C:\ProgramData\LarisVMS\models` (Windows) ou `/var/lib/larisvms/models` (Linux) sur le nœud ; sous Linux, vérifiez que le compte larisvms peut le lire. Si les métadonnées du modèle décrivent son décodeur, sa taille d’entrée et ses libellés, il fonctionne tel quel. Sinon, ajoutez un fichier `.json` du même nom qui fournit ce qui manque. **Actualiser** liste chaque modèle trouvé par les nœuds et signale ceux dont les métadonnées sont incomplètes. Un modèle avec un avertissement peut être sélectionné mais ne s’exécutera pas tant que l’avertissement n’est pas corrigé.

## Ajustement du format

Comment l’image d’une caméra s’adapte à l’entrée carrée du modèle :

- **Bandes noires** (par défaut) : conserve les proportions et complète avec des bandes noires.
- **Étirer** : écrase l’image pour remplir le carré, ce qui déforme les formes.
- **Tranche** : découpe l’image en carrés se chevauchant à pleine résolution. C’est idéal pour les objets petits ou lointains sur des caméras grand angle, mais coûte environ 2× le travail sur une caméra 16:9. Elle nécessite le prétraitement par GPU, et l’active automatiquement. Sur un GPU Intel (OpenVINO), utilisez plutôt **Bandes noires** : Tranche y traite chaque tuile séparément et consomme bien plus de CPU et de GPU.

Le **prétraitement des images par GPU** déplace la conversion des couleurs du CPU vers le GPU, ce qui aide sur les nœuds avec de nombreuses caméras.

## Seuils

- **Confiance** : le score minimal pour qu’une détection compte. Plus bas détecte plus d’objets mais ajoute des faux positifs. Augmentez-le sur une caméra qui détecte sans cesse mal quelque chose.
- **IoU** : de combien deux cadres doivent se chevaucher pour être fusionnés en un seul objet.
- **Flux de détection** : Secondaire est plus léger ; Principal voit plus de détails.
- **Orientation** : certaines caméras montées dans des couloirs signalent un flux paysage mais envoient une vidéo portrait. Réglez **Portrait** sur ces caméras pour que la détection et les instantanés ne soient pas écrasés.
- **Fréquence d’images de détection max.** : images par seconde et par caméra qui atteignent le modèle. **5 à 7 ips suffisent pour une détection et un suivi précis.** Des fréquences plus élevées ajoutent de la charge au GPU sans améliorer les résultats. 0 : aucune limite.

## Instantanés

Chaque objet suivi reçoit un instantané, recadré à partir de sa meilleure image.

- **Délai d’inactivité** : combien de temps un objet peut rester invisible avant la clôture de son instantané.
- **Signaler les objets immobiles** : signale aussi les objets présents mais immobiles, comme une voiture garée.
- **Précision du mouvement des instantanés** : clôt un instantané peu après le départ de son objet, afin qu’un objet ultérieur du même type ne soit pas fusionné avec lui. **Délai de départ** est la durée d’attente. Si elle est trop courte, un objet qui marque une pause est scindé en deux instantanés.
- **Marge de recadrage de l’instantané** : marge supplémentaire autour de l’objet, en pourcentage de son cadre.

Plusieurs objets du même type dans un instantané s’affichent sous forme de nombre (×2). Chacun est aussi conservé séparément avec ses propres couleurs et sa propre vitesse.

## Couleurs des objets

La couleur de chaque objet suivi est lue sur son image la plus nette : une couleur pour les véhicules, les animaux et les autres objets, et des couleurs de chemise et de pantalon pour les personnes. Les instantanés affichent un badge pour chacune, peint de cette couleur, et les sections **Couleur**, **Chemise** et **Pantalon** du filtre Instantanés restreignent les résultats aux couleurs que vous cochez. Les alertes de détection peuvent aussi filtrer par couleur.

Les couleurs proviennent de l’image, pas du modèle, donc elles fonctionnent avec n’importe quel détecteur. Les couleurs juste à l’extérieur du cadre sont aussi échantillonnées puis écartées, afin que la pelouse autour d’un chien ou la route autour d’une voiture ne l’emporte pas. Ce sont malgré tout des estimations au mieux : les scènes chargées, les objets qui se chevauchent et l’éclairage peuvent donner une mauvaise couleur. L’éclairage compte le plus : l’ombre, les phares et la balance des blancs décalent les couleurs, et une voiture gris clair peut sembler argentée ou blanche. Tant qu’une caméra est en mode nuit noir et blanc (IR), aucune couleur n’est enregistrée. Désactivez-les avec **Couleurs des objets** sous **Paramètres → Détection IA**.

## Contrôles de vitesse

Un contrôle de vitesse chronomètre les objets entre deux lignes tracées en travers d’une route. Sur la page **Contrôles de vitesse** de la caméra (depuis **Caméras → Modifier**), cliquez sur **Nouveau contrôle de vitesse**, cliquez sur les deux extrémités de la ligne **A**, puis sur les deux extrémités de la ligne **B**, et saisissez la distance réelle entre les lignes, mesurée le long de la route. Chaque objet suivi qui franchit les deux lignes reçoit une vitesse, affichée sur son cadre en direct et sur son instantané. **Sens** chronomètre dans les deux sens par défaut ; choisissez **De A vers B uniquement** ou **De B vers A uniquement** pour chronométrer une voie d’une route à double sens. Les **Unités de vitesse** (km/h ou mph) se trouvent sous **Paramètres → Détection IA**.

Un objet qu’un contrôle chronomètre est enregistré comme en mouvement même s’il semble par ailleurs immobile, comme un véhicule qui roule droit vers la caméra. Le chronométrage utilise le milieu du bas de chaque cadre, là où l’objet touche le sol ; tracez donc les lignes sur la surface de la route. Pour une bonne mesure :

- Tracez les lignes en travers du sens de circulation, sur un sol plat, et aussi éloignées que la vue le permet tant que les objets restent bien visibles.
- Mesurez soigneusement la distance : comptez vos pas, ou utilisez l’outil de mesure d’une carte.
- Vérifiez une fois avec un véhicule qui passe à une vitesse connue, et ajustez la distance si la mesure est erronée.

Les mesures sont des estimations. La fréquence d’images de détection de la caméra limite la précision avec laquelle un franchissement est chronométré ; les contrôles courts et les véhicules rapides sont donc les moins précis. L’enregistrement d’un contrôle redémarre la détection IA de la caméra.

Un contrôle peut avoir une **limite de vitesse** (facultative). Les vitesses supérieures sont affichées en rouge et comptées séparément dans la carte thermique des vitesses.

Les vitesses mesurées apparaissent à plusieurs endroits :

- **Vue en direct** : sur le cadre de chaque objet tant qu’il est en vue.
- **Instantanés** : un badge ⏱ sur la fiche, et un filtre **Vitesse** (« à partir de ») dans la liste des filtres.
- **Lecture** : un repère sur la chronologie à chaque mesure (rouge au-dessus de la limite ; survolez pour les détails), et un badge sur la vidéo tant que l’objet est à l’écran.
- **Tableau de bord** : le widget **Journal des vitesses** affiche les dernières mesures. Cliquez sur son titre pour le journal complet, avec tri, filtrage et téléchargement CSV.
- **Activité** : passez à **Vitesses** pour une carte thermique de la vitesse moyenne, de la vitesse maximale, du nombre au-dessus de la limite ou du nombre mesuré, par jour et par heure. L’historique est conservé aussi longtemps que l’historique d’activité, bien après la disparition des enregistrements.
- **Alertes** : une règle « Vitesse supérieure à une limite ».

## Mouvement

Les instantanés, les alertes et les cadres **En mouvement** en direct ne comptent que les objets qui vont quelque part. Le cadre d’un détecteur tremble un peu d’une image à l’autre, même autour d’une voiture garée ; quelques pixels de changement ne suffisent donc pas. **Détection de mouvement** sous **Paramètres → Détection IA**, ou par caméra dans **Caméras → Modifier**, détermine comment cela est jugé.

**Standard** (la valeur par défaut) examine la forme de la trajectoire récente de chaque objet :

- Tout ce qui se déplace régulièrement dans une direction compte en quelques images (une demi-seconde environ à 7 ips), qu’il s’agisse d’une voiture qui traverse la vue en moins d’une seconde ou d’un camion qui sort d’une allée. Les pas de chaque objet sont comparés au tremblement de son propre cadre, donc un grand objet n’a pas à parcourir plus de distance qu’un petit.
- Quelque chose qui avance plus lentement que le tremblement de son cadre, une fraction de la vitesse de la marche, compte une fois que sa trajectoire a suivi une ligne régulière pendant quelques secondes. Le tremblement va et vient, donc il ne construit jamais de ligne.
- La distance qu’un objet doit parcourir croît avec sa taille, mais plus lentement que la taille elle-même. Un grand camion n’a pas à franchir d’abord la moitié de sa propre longueur.
- Un objet qui entre par le bord de l’image, ou qui sort de derrière un poteau ou un arbre, est jugé d’après le côté de son cadre qui est visible.
- Un objet qui roule droit vers la caméra ou s’en éloigne compte à mesure qu’il grandit ou rétrécit.
- Le cadre d’une voiture garée qui change quand quelqu’un passe devant ne compte pas.

La **Sensibilité au mouvement** (Standard uniquement) est **Normale** par défaut. **Élevée** détecte le mouvement plus tôt et **Faible** ignore davantage le tremblement. Baissez-la sur une caméra où une voiture garée ou un buisson qui se balance est signalé comme en mouvement, et augmentez-la là où des objets lents sont manqués.

Un cadre qui change simplement de forme, comme celui d’une plante en pot quand le détecteur inclut les feuilles un instant et pas le suivant, ou celui d’une voiture garée quand quelque chose passe devant, ne compte pas. Le mouvement doit se construire sur plusieurs images, pas se produire d’un seul coup.

**Hérité** est la règle précédente : un objet compte dès que son centre s’est déplacé de la moitié de la taille de son cadre en 2 secondes. Utilisez-la si Standard se comporte mal sur une caméra.

Un objet qui était en mouvement et disparaît derrière un arbre, un poteau ou une voiture garée reste le même objet lorsqu’il ressort plus loin sur la même ligne en environ 30 images analysées (environ 5 secondes à 6 ips) ; il est donc compté une fois et garde une seule trajectoire. Il doit aussi être du même type d’objet et d’une taille similaire, et sa couleur doit correspondre lorsque les deux peuvent être déterminées. Quelque chose qui ressort en allant dans une autre direction, ou après plus longtemps, est un nouvel objet.

## Objets en mouvement

La trajectoire de chaque objet en mouvement dans l’image est conservée avec son événement, pour la carte thermique **Scène** de la page Activité.

**Objets en mouvement** sous **Paramètres → Détection IA** choisit quels types d’objets peuvent compter comme en mouvement. Par défaut, ce sont les **Personnes**, les **Véhicules** et les **Animaux**. Tout le reste est quand même détecté, et s’affiche comme un cadre immobile avec **Immobile** activé, mais ne compte jamais comme en mouvement, donc il ne peut pas déclencher d’instantané ni d’alerte. Choisissez d’autres objets un par un dans la liste **Autres objets** : un colis livré apparaît généralement comme une valise, un sac à dos ou un sac à main. Pour un modèle personnalisé, saisissez ses propres noms d’objets, séparés par des virgules.

## Objets ignorés

**Objets ignorés** sous **Paramètres → Détection IA** désactive entièrement certains types d’objets. Ils sont écartés dès que le modèle les signale, donc ils n’ont jamais de cadre, d’instantané, d’événement ni d’alerte. Utilisez-le pour ce que le modèle confond sans cesse sur vos caméras, comme une terrasse qu’il prend pour un avion. Cochez des catégories entières (**Personnes**, **Véhicules**, **Animaux** et **Autres objets**) ou des objets individuels dans la liste. L’orthographe de l’un ou l’autre modèle correspond, donc ignorer **airplane** ignore aussi **aeroplane**. Pour un modèle personnalisé, saisissez ses propres noms d’objets, séparés par des virgules.

La page **Modifier** d’une caméra peut choisir sa propre liste à la place de la liste globale : choisissez **Choisir pour cette caméra** sous **Objets ignorés**. Ne rien choisir détecte tout sur cette caméra, même ce que la liste globale ignore. L’enregistrement redémarre la détection de cette caméra, ce qui ne réinitialise que le suivi.

## Gigue

Le **seuil de gigue** est le plus petit mouvement en pixels qui compte, quelle que soit la taille de l’objet. En mode Hérité, le **rejet de la gigue des objets immobiles** lisse le tremblement d’un véhicule garé lointain ; il peut aussi maintenir comme immobile un objet réellement lent, c’est pourquoi il est désactivé par défaut. Il ne s’applique pas à Standard, qui gère lui-même le tremblement.

## Visages

La détection des visages cherche le visage de chaque personne suivie et reconnaît les personnes que vous avez nommées. Elle est désactivée par défaut : activez-la sous **Paramètres → Détection IA → Visages**, ou pour une caméra avec **Détection des visages** sur sa page **Modifier**. Elle ne fonctionne que sur les caméras dont la détection IA est activée, car elle cherche les visages sur les personnes que cette détection suit.

- **Un visage par passage.** Tant qu’une personne est suivie, son visage est regardé plusieurs fois par seconde et seule la meilleure vue est gardée : la plus grande, la plus nette, la plus de face. Quelqu’un qui passe derrière un arbre et ressort sur le même trajet reste une seule personne, avec un seul visage, et non une pile de visages presque identiques.
- **Les instantanés montrent le visage.** Dès qu’un visage net est vu, l’instantané de la personne est pris sur cette image, en pleine résolution, et une prise de vue ultérieure de son dos ne le remplace plus. Seule une meilleure vue le fait : un visage reconnu l’emporte sur un inconnu, puis le visage le plus net et le plus de face gagne.
- **Pleine résolution.** Les images de détection ne font qu’environ 640 pixels de large, trop peu pour un visage à plus de quelques mètres ; une caméra avec les visages activés prend donc aussi des images en pleine résolution du même flux quelques fois par seconde, uniquement pour les visages. Elles sont prélevées sur le même décodage que la détection, si bien que le flux n’est toujours décodé qu’une fois. Les visages ont besoin de pixels : le flux **Principal**, ou un flux secondaire d’au moins 720p (**Flux de détection** sur la page **Modifier** de la caméra), fonctionne le mieux.
- **Seuls les visages nets sont conservés.** Un visage trop petit, flou ou de profil pour reconnaître qui que ce soit est ignoré : il n’est ni enregistré, ni reconnu, ni utilisé pour un instantané. Deux paramètres sous **Paramètres → Détection IA → Visages**, pour toutes les caméras, fixent le seuil. **Plus petit visage conservé** fait de 40 à 120 pixels de haut (40 par défaut). **Netteté minimale des visages** (35 % par défaut) pondère la netteté, à quel point le visage est de face, sa taille et la certitude du détecteur. Survolez un visage dans les pages **Personnes** pour voir sa netteté. Si des visages peu nets apparaissent encore, augmentez-la ; si des visages nets manquent, baissez-la. Les visages doivent avoir des repères disposés comme un visage (les yeux au-dessus du nez, le nez au-dessus de la bouche), pour que l’arrière ou le dessus d’une tête ne soit pas pris pour un visage, et une **Confiance de la détection des visages** de 75 % par défaut. **Supprimer les visages peu nets** sur la page **Personnes** supprime les visages enregistrés sous la confiance de détection actuelle, même ceux placés à la main, et les visages sous la netteté actuelle, sauf ceux placés à la main et les images choisies.
- **Regroupement.** Les visages qui se ressemblent sont regroupés automatiquement en personnes, comme le font les applications photo. Un groupe se forme dès que trois visages semblables sont trouvés (**Visages pour créer un groupe**), et **Distance de regroupement** fixe à quel point ils doivent se ressembler.
- **Nommer.** La page **Personnes** affiche chaque groupe. Donnez-lui un nom, et cette personne est reconnue sur toutes les caméras à partir de ce moment : en direct, dans les instantanés, sur la page Activité et dans les alertes. Chaque nom appartient à une seule personne : si un groupe s’avère être quelqu’un déjà nommé, fusionnez-le avec cette personne au lieu de lui donner le même nom. **Ajouter une personne à partir d’une photo** nomme quelqu’un avant même qu’il passe devant une caméra. Pour changer l’image d’une personne, ouvrez **Changer d’image à partir d’un instantané** sur sa page et choisissez l’un des instantanés où elle a été reconnue, ou utilisez **Utiliser comme image** sous l’un de ses visages.
- **Corriger les erreurs.** Si une personne apparaît dans plusieurs groupes (par exemple un le jour et un la nuit sous infrarouge), fusionnez-les : chacune de ses apparences compte alors comme cette seule personne. Chaque personne garde jusqu’à 20 visages de référence, choisis pour couvrir ses différentes apparences (jusqu’à 40 pour les personnes fusionnées), afin que chacune soit reconnue. Sur la page d’une personne, cochez des visages pour les déplacer vers quelqu’un d’autre, ou marquez-les **Pas cette personne** : ils retournent parmi les visages non attribués, où vous pouvez les déplacer vers la bonne personne, et le regroupement ne les attribuera plus à personne. Les visages de référence d’une personne excluent les copies d’une même vue et les visages qui ne ressemblent à aucun des autres, pour qu’un visage mal placé ne fasse pas correspondre des inconnus. **Peut-être la même personne** suggère des groupes à fusionner.
- **Noms sur les instantanés et la vidéo en direct.** Activez **Noms sur les instantanés** pour afficher qui a été reconnu sur chaque instantané, et filtrer les instantanés par personne. En direct, **Noms** (à côté de En mouvement, Immobile et Couleur) indique les personnes reconnues au-dessus de leur visage.
- **Activité.** Sur la page **Activité**, cochez des personnes sous **Personnes** pour ne voir que quand et où elles ont été vues. Sous **Scène**, **Afficher leurs trajets** trace les trajets parcourus sur la carte de chaleur. Les trajets et la carte de chaleur restent après la suppression des enregistrements, aussi longtemps que l’historique d’activité.
- **Qui peut le voir.** L’autorisation **Faces.View** affiche les personnes, les noms, les badges et leur activité. **Faces.Edit** les nomme, les fusionne, les déplace et les supprime. Pour toute personne sans Faces.View, le serveur retire les noms au lieu de seulement les masquer. Nommer, fusionner et supprimer sont inscrits au journal d’audit.
- **Combien de temps les visages sont gardés.** Les visages partent avec leurs enregistrements. **Garder les visages inconnus** garde plutôt les visages des personnes que personne n’a nommées pendant ce nombre de jours (0 les garde aussi longtemps que les enregistrements). Les visages de référence d’une personne nommée restent jusqu’à ce que vous la supprimiez. Les miniatures des visages sont stockées dans la base de données du serveur.
- **Masques de confidentialité.** Un visage dans une zone de confidentialité n’est jamais gardé.

La reconnaissance faciale produit des données biométriques. Dans de nombreux pays (le RGPD dans l’UE et au Royaume-Uni, le BIPA de l’Illinois, et d’autres), son enregistrement exige une base légale, une information ou un consentement. Vérifiez ce qui s’applique à vous avant de l’activer, et gardez **Garder les visages inconnus** court.

## Modèles de visage

Deux modèles sont intégrés et se téléchargent depuis le serveur la première fois qu’un enregistreur en a besoin (le serveur a besoin d’un accès sortant à Hugging Face une fois, ou copiez les fichiers dans son dossier `detection-models`) :

- **yunet** trouve les visages : YuNet d’OpenCV (licence MIT), environ 230 Ko, assez rapide sur un processeur.
- **auraface** les reconnaît : AuraFace v1 de fal (Apache 2.0), un modèle de type ArcFace avec des embeddings de 512 valeurs, environ 260 Mo.

Pour utiliser les vôtres, placez les fichiers `.onnx` dans `models/faces` sur chaque enregistreur, chacun à côté d’un fichier `.json` du même nom, et saisissez le nom du modèle (le nom du fichier sans `.onnx`) sous **Modèles de visage**. Pour buffalo_l d’InsightFace, il s’agit de `det_10g.onnx` (un détecteur) et `w600k_r50.onnx` (un modèle de reconnaissance) de son `buffalo_l.zip`, avec ceci comme `det_10g.json` et `w600k_r50.json` :

```json
{ "task": "face-detection", "decoder": "scrfd", "inputSize": 640 }
{ "task": "face-embedding", "embeddingModel": "buffalo_l-w600k_r50" }
```

Les modèles pré-entraînés d’InsightFace sont sous licence pour la recherche non commerciale uniquement, donc LarisVMS ne les télécharge jamais ; vérifiez d’abord que votre usage est autorisé.

Vous pouvez changer le détecteur et le modèle de reconnaissance séparément. Un nouveau détecteur conserve les visages de référence de chacun tels quels : essayez-le donc d’abord. Les visages d’un modèle de reconnaissance ne peuvent pas être comparés à ceux d’un autre. Lorsque vous enregistrez un nouveau modèle de reconnaissance, un enregistreur reconnaît à nouveau les visages de référence de chaque personne avec lui, pour que les personnes soient conservées. **Recalculer les visages de référence** le relance à la main. Les anciens visages de référence restent, donc revenir en arrière ne coûte rien. Dès que le premier visage du nouveau modèle arrive, les visages non regroupés sont reconnus à nouveau avec lui et regroupés à nouveau, si bien que des visages qui ne correspondaient à personne peuvent correspondre maintenant. Ils n’envoient pas d’alertes de visage.

## Moteur externe

**Service HTTP externe** n’exécute aucun modèle sur le nœud. Chaque image est envoyée à un serveur d’inférence que vous exploitez, qui renvoie les cadres en JSON. Utilisez-le pour les modèles que LarisVMS ne fournit pas, ou pour les nœuds sans GPU. Le suivi, les instantanés, la chronologie et la superposition en direct fonctionnent de la même façon.

Le service doit exposer `POST /v1/detect`, `GET /v1/models` et `GET /healthz`. **Tester** vérifie la connexion et charge la liste des modèles. La **clé API** est envoyée comme jeton Bearer. **Transport** : JPEG fonctionne avec n’importe quel service. Les modes bruts YUV et BGRA évitent l’encodage JPEG mais utilisent 4 à 10× la bande passante, et ne fonctionnent que si le modèle les annonce.
