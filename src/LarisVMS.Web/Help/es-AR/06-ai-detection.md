# Detección de IA

Detección de objetos en el nodo: modelos, hardware, umbrales, capturas y el backend externo.

Cada nodo puede correr detección de objetos en tiempo real en sus cámaras. Los objetos detectados reciben cajas delimitadoras en vivo, una marca de color en la línea de tiempo, una insignia en el mosaico en vivo y una captura recortada. Una detección también cuenta como movimiento para la grabación en modo Movimiento. La detección corre en un proceso separado, así que un problema de GPU o de driver nunca detiene la grabación.

Activala por cámara con **Vigilar esta cámara por objetos**. Solo hacen falta **5–7 fps por cámara** para una detección precisa, así que limitá ahí la [velocidad de cuadros](#thresholds) para mantener baja la carga de la GPU. Los valores predeterminados globales están en **Configuración → Detección de IA**. Los nodos y las cámaras pueden anular la mayoría de ellos.

## Hardware

Un paquete de nodo cubre cada máquina. Al arrancar, el servicio de visión elige un backend para el hardware que encuentra:

| Hardware | Windows | Linux | Necesita en el nodo |
|---|---|---|---|
| GPU NVIDIA | CUDA (vuelve a DirectML) | CUDA (vuelve a la CPU) | CUDA 12 y cuDNN 9 (ver los requisitos abajo) |
| GPU Intel | OpenVINO (vuelve a DirectML) | OpenVINO (vuelve a la CPU) | Un driver de gráficos Intel actual; en Linux, el compute runtime de Intel (`intel-opencl-icd`) |
| GPU AMD | DirectML | CPU | Un driver de GPU actual |
| Sin GPU | CPU | CPU | Nada |

La página de edición del nodo muestra los aceleradores detectados, y su configuración **Acelerador** puede forzar uno. Los modelos nunca vienen incluidos. Un nodo trae los modelos YOLOX integrados desde el servidor, y los otros modelos van en `C:\ProgramData\LarisVMS\models` (Windows) o `/var/lib/larisvms/models` (Linux) en el nodo.

Debian 13 no tiene el paquete `intel-opencl-icd`. Instalá el de las versiones publicadas por Intel, con los pasos de su página: [26.27.39122.11](https://github.com/intel/compute-runtime/releases/tag/26.27.39122.11) para Core de 11.ª generación (Tiger Lake), Arc y posteriores, o [24.35.30872.36](https://github.com/intel/compute-runtime/releases/tag/24.35.30872.36) para gráficos anteriores. La imagen de Docker del nodo ya trae los dos.

Requisitos de NVIDIA para el backend CUDA (ONNX Runtime 1.24, compilado con CUDA 12.8):

| | Linux | Windows |
|---|---|---|
| Driver NVIDIA | 570.26 o posterior | 570.65 o posterior |
| CUDA | 12.8 o un 12.x posterior | 12.8 o un 12.x posterior |
| cuDNN | 9.x | 9.x |
| GPU | Turing (serie RTX 20, serie GTX 16) o posterior; Pascal y Maxwell necesitan cuDNN 9.10.2 o anterior | igual |
| TensorRT (opcional) | 10.x | 10.x |

La página **Nodos** avisa cuando el driver NVIDIA de un nodo es demasiado viejo para CUDA. En Linux, instalá CUDA y cuDNN desde el repositorio apt o dnf de NVIDIA (`cuda-libraries-12-8` y `libcudnn9-cuda-12`); el nodo los encuentra por la ruta de bibliotecas del sistema o en `/usr/local/cuda/lib64`. La aceleración por GPU en Linux todavía no se probó en hardware real.

## Módulos aceleradores de IA

Un nodo sin una GPU grande puede ejecutar la detección de objetos en un chip de IA dedicado. **El modo automático nunca elige uno**: elegilo en la opción **Acelerador** del nodo. La página de edición del nodo lista los módulos que encontró.

| Módulo | Plataformas | Modelo integrado | Tus propios modelos | Qué instalar en el nodo |
|---|---|---|---|---|
| **Intel NPU** (Core Ultra) | Windows, Linux | YOLOX, como en una GPU | `.onnx` con tamaño de entrada fijo | El driver Intel NPU (Linux: `intel-npu-driver`, kernel 6.3 o posterior) |
| **Google Coral Edge TPU** (USB, PCIe, M.2) | Linux | SSDLite MobileDet (COCO, 320 px) | `*_edgetpu.tflite` | `libedgetpu1-std`; para PCIe/M.2, también `gasket-dkms` |
| **Hailo-8 / Hailo-8L** | Linux | ninguno | `.hef` compilado para tu chip | HailoRT 4.20 y `hailort-pcie-driver` (de la zona de desarrolladores de Hailo) |
| **Rockchip NPU** (experimental) | Placas ARM64 | ninguno | `.rknn` | `librknnrt`; requiere un build ARM64 del nodo, que todavía no existe |

- **Qué se ejecuta dónde.** En un Coral, un Hailo o una NPU Rockchip, solo la detección de objetos se ejecuta en el módulo. Los rostros se ejecutan en la GPU que el nodo usaría si no, o en la CPU. En la Intel NPU, las dos cosas se ejecutan en la NPU.
- **Modelo integrado.** Solo el Coral tiene uno. Se descarga del servidor la primera vez, como YOLOX, a partir de los datos de prueba del Coral de Google.
- **Un modelo para el Hailo.** Descargá un HEF del [Hailo Model Zoo](https://github.com/hailo-ai/hailo_model_zoo), compilado para tu chip (el Hailo-8 y el 8L necesitan cada uno el suyo) y tu versión de HailoRT. Ponelo en la carpeta de modelos con un archivo `.json` que lo acompañe con el mismo nombre. Si es el único, se usa sin elegirlo. Para YOLOv6n, `yolov6n.json` es `{ "decoder": "HailoNms", "inputSize": 640, "labels": "coco80" }`. Revisá la licencia del modelo: muchos modelos del Model Zoo son GPL.
- **Solo cuadros enteros.** Estos chips reciben una imagen de tamaño fijo por llamada, así que el ajuste **Slice** no se aplica: reducen el cuadro entero con franjas.
- **Compartir.** Un módulo atiende a todas las cámaras del nodo, un cuadro por vez. Un Coral procesa unos 100 cuadros por segundo en total. Cuando las cámaras piden más, los cuadros se descartan en vez de demorarse, y el log del nodo lo indica. Bajá la **velocidad de detección** o pasá cámaras a otro nodo. La página **Nodos** muestra el módulo junto al nodo, con cuánto esperan los cuadros.
- **Tus propios modelos.** Poné el archivo en la carpeta de modelos con un archivo `.json` que lo acompañe con el mismo nombre, después elegí **Modelo personalizado** y seleccionalo:

```json
{ "decoder": "TfLiteSsd", "inputSize": 320, "labels": "coco90" }
```

`decoder` es `TfLiteSsd` (posprocesamiento de detección de TFLite: SSD, EfficientDet-Lite), `Yolo` (exportaciones YOLOv8/11), `HailoNms` (un HEF con NMS en el chip) o `RknnYolo` (YOLOv8 de rknn_model_zoo). `labels` es `"coco80"`, `"coco90"` (el mapa COCO de 90 posiciones de TensorFlow), un array o un `labelsFile` en la carpeta de modelos. `channelOrder` es `"RGB"` (predeterminado) o `"BGR"`.

**En Docker**, pasale el dispositivo al contenedor (las líneas están en `compose.node.yml`): `/dev/apex_0` para un Coral PCIe, todo `/dev/bus/usb` para un Coral USB (reaparece en una dirección nueva cuando carga su firmware), `/dev/hailo0` más la biblioteca HailoRT del host para un Hailo, o `/dev/accel` para una Intel NPU. La imagen del nodo ya trae el runtime del Coral. Con los paquetes de Linux, el usuario del nodo se agrega a los grupos que usan estos dispositivos, y se instala una regla para el Coral USB.

El soporte para Coral y Hailo todavía no se probó en hardware real.

## Backend lento

Si un nodo NVIDIA no puede usar CUDA, la detección de IA vuelve a DirectML (a la CPU en Linux), que corre varias veces más lento. Se analizan menos cuadros, la GPU se calienta, y objetos rápidos como autos que pasan pueden no detectarse. La página **Nodos** después muestra **⚠️ IA en DirectML** junto al nodo, con el motivo, y los Super Administradores reciben una notificación.

La causa habitual es un cuDNN faltante, o un driver NVIDIA más viejo de lo que necesita CUDA 12.8. En Windows, instalá el CUDA Toolkit 12.x y cuDNN 9.x para CUDA 12 en el nodo, desde la descarga de cuDNN de NVIDIA o con `pip install nvidia-cudnn-cu12`. En Linux, instalá `cuda-libraries-12-8` y `libcudnn9-cuda-12` desde el repositorio de NVIDIA. El nodo los encuentra en 10 minutos (en Windows los copia junto a su backend de IA) y reinicia la detección en CUDA.

## Familias de modelos

El modelo corre una vez por nodo y sirve a todas las cámaras de ese nodo, así que la configuración del modelo es por nodo, no por cámara.

- **Auto / YOLOX**: el predeterminado. Rápido, no necesita letterboxing, y funciona bien en GPUs de bajo consumo y no NVIDIA. **Tamaño YOLOX** va de Nano (el más rápido) a X (el más preciso). Usá Nano o Tiny en máquinas de bajo consumo y L o X en GPUs potentes.
- **D-FINE**: experimental. Los resultados pueden ser impredecibles, y objetos que quedan a caballo entre dos mosaicos en el modo Slice pueden perderse o duplicarse. **Pesos**: Obj2Coco conoce 80 tipos de objeto (pequeño o mediano), y Obj365 conoce 365.
- **Personalizado**: cualquier modelo `.onnx` que pongas en la carpeta de modelos del nodo. Ver [Modelos personalizados](#custom-models).

Cambiar el modelo reinicia la detección de cada cámara.

## TensorRT

**D-FINE TensorRT** solo hace algo cuando el nodo tiene TensorRT habilitado (`Vision:EnableTensorRt`) y el SDK de TensorRT 10.x instalado. **FP32** da una aceleración segura. **FP16** es el más rápido; si el motor de una cámara se desborda en FP16, se reconstruye automáticamente en FP32. El primer arranque en cada resolución de cámara tarda varios minutos en compilar el motor.

## Modelos personalizados

Poné un archivo `.onnx` en `C:\ProgramData\LarisVMS\models` (Windows) o `/var/lib/larisvms/models` (Linux) en el nodo; en Linux, asegurate de que la cuenta larisvms pueda leerlo. Si los metadatos propios del modelo describen su decodificador, su tamaño de entrada y sus etiquetas, funciona tal cual. Si no, agregá un archivo `.json` con el mismo nombre que provee lo que falta. **Actualizar** enumera cada modelo que encontraron los nodos, y marca los que tienen metadatos incompletos. Un modelo con una advertencia se puede seleccionar, pero no corre hasta que se corrige la advertencia.

## Ajuste de aspecto

Cómo encaja el cuadro de una cámara en la entrada cuadrada del modelo:

- **Letterbox** (predeterminado): conserva las proporciones y rellena con barras negras.
- **Estirar**: aplasta el cuadro para llenar el cuadrado, lo que distorsiona las formas.
- **Slice**: corta el cuadro en cuadrados superpuestos de resolución completa. Es mejor para objetos pequeños o lejanos en cámaras anchas, pero cuesta unas 2× el trabajo en una cámara 16:9. Necesita preprocesamiento en GPU, y lo activa automáticamente. En una GPU Intel (OpenVINO), usá **Letterbox**: ahí Slice procesa cada recorte por separado y usa mucho más CPU y GPU.

El **preprocesamiento de cuadros en GPU** mueve la conversión de color de la CPU a la GPU, lo que ayuda en nodos con muchas cámaras.

## Umbrales

- **Confianza**: el puntaje mínimo para que una detección cuente. Más bajo detecta más objetos pero agrega falsos positivos. Subilo en una cámara que sigue detectando mal algo.
- **IoU**: cuánto deben superponerse dos cajas para unirse como un objeto.
- **Stream de detección**: Sub es más liviano; Principal ve más detalle.
- **Orientación**: algunas cámaras montadas en pasillos reportan un stream apaisado pero envían video en retrato. Configurá **Retrato** en esas cámaras para que la detección y las capturas no se aplasten.
- **Velocidad de cuadros máxima de detección**: cuadros por segundo por cámara que llegan al modelo. **5–7 fps alcanzan para una detección y seguimiento precisos.** Las velocidades más altas agregan carga de GPU sin mejorar los resultados. 0 no es límite.

## Capturas

Cada objeto rastreado recibe una captura, recortada de su mejor cuadro.

- **Tiempo de inactividad**: cuánto tiempo un objeto puede pasar sin verse antes de que su captura se cierre.
- **Reportar objetos inactivos**: también reportar objetos presentes pero sin moverse, como un auto estacionado.
- **Precisión de movimiento de captura**: cierra una captura poco después de que su objeto sale, para que un objeto posterior del mismo tipo no se fusione en ella. **Gracia de salida** es cuánto esperar. Si es demasiado corto, un objeto que se detiene se divide en dos capturas.
- **Margen de recorte de captura**: espacio extra alrededor del objeto, como porcentaje de su caja.

Varios objetos del mismo tipo en una captura se muestran como un conteo (×2). Cada uno también se conserva por separado con sus propios colores y velocidad.

## Colores de objetos

El color de cada objeto rastreado se lee de su cuadro más claro: un color para vehículos, animales y otros objetos, y colores de camisa y pantalón para personas. Las capturas muestran una insignia para cada uno, pintada en ese color, y las secciones **Color**, **Camisa** y **Pantalón** del filtro de Capturas acotan los resultados a los colores que marcás. Las alertas de detección también pueden filtrar por color.

Los colores vienen de la imagen, no del modelo, así que funcionan con cualquier detector. Los colores justo fuera de la caja también se muestrean y se dejan de lado, para que el pasto alrededor de un perro o la ruta alrededor de un auto no ganen. Igual son estimaciones de mejor esfuerzo: las escenas cargadas, los objetos superpuestos y la luz pueden dar el color equivocado. La luz es lo que más importa: la sombra, las luces delanteras y el balance de blancos cambian los colores, y un auto gris claro puede leerse como plateado o blanco. Mientras una cámara está en modo nocturno blanco y negro (IR) no se registra ningún color. Desactivalo con **Colores de objetos** en **Configuración → Detección de IA**.

## Trampas de velocidad

Una trampa de velocidad cronometra objetos entre dos líneas a través de una ruta. En la página **Trampas de velocidad** de la cámara (desde **Cámaras → Editar**), hacé clic en **Nueva trampa de velocidad**, hacé clic en los dos extremos de la línea **A**, después en los dos extremos de la línea **B**, e ingresá la distancia real entre las líneas, medida a lo largo de la ruta. Cada objeto rastreado que cruza ambas líneas recibe una velocidad, mostrada en su caja en vivo y en su captura. **Dirección** cronometra en ambos sentidos por defecto; elegí **Solo de A a B** o **Solo de B a A** para cronometrar un carril de una ruta de doble sentido. **Unidades de velocidad** (km/h o mph) están en **Configuración → Detección de IA**.

Un objeto que una trampa cronometra se registra como en movimiento aun si de otro modo parece quieto, como un vehículo que viene directo hacia la cámara. El cronómetro usa el centro inferior de cada caja, donde el objeto toca el suelo, así que dibujá las líneas sobre la superficie de la ruta. Para una buena lectura:

- Dibujá las líneas a través de la dirección de viaje, sobre terreno plano, y tan separadas como permita la vista mientras los objetos siguen bien visibles.
- Medí la distancia con cuidado: pacéala, o usá la herramienta de medición de un mapa.
- Verificala una vez con un vehículo que pase a una velocidad conocida, y ajustá la distancia si la lectura está desviada.

Las lecturas son estimaciones. La velocidad de cuadros de detección de la cámara limita qué tan preciso es el cronómetro de un cruce, así que las trampas cortas y los vehículos rápidos son los menos precisos. Guardar una trampa reinicia la detección de IA de la cámara.

Una trampa puede tener un **límite de velocidad** (opcional). Las velocidades sobre él se muestran en rojo y se cuentan por separado en el mapa de calor de velocidades.

Las velocidades medidas aparecen en varios lugares:

- **En vivo**: en la caja de cada objeto mientras está a la vista.
- **Capturas**: una insignia ⏱ en la tarjeta, y un filtro **Velocidad** («igual o sobre») en la lista de filtros.
- **Reproducción**: una marca en la línea de tiempo en cada medición (roja cuando supera el límite; pasá el mouse para ver detalles), y una insignia sobre el video mientras el objeto está en pantalla.
- **Tablero**: el widget **Registro de velocidades** muestra las últimas mediciones. Hacé clic en su título para ver el registro completo, con orden, filtrado y descarga CSV.
- **Actividad**: cambiá a **Velocidades** para un mapa de calor de velocidad promedio, velocidad máxima, cantidad sobre el límite o cantidad medida, por día y hora. El historial se conserva tanto como el historial de actividad, mucho después de que las grabaciones se fueron.
- **Alertas**: una regla «Velocidad sobre un límite».

## Movimiento

Las capturas, las alertas y las cajas **En movimiento** en vivo solo cuentan objetos que van a algún lado. La caja de un detector tambalea un poco de cuadro a cuadro aun alrededor de un auto estacionado, así que unos pocos píxeles de cambio no alcanzan. La **Detección de movimiento** en **Configuración → Detección de IA**, o por cámara en **Cámaras → Editar**, decide cómo se juzga esto.

**Estándar** (el predeterminado) mira la forma de la trayectoria reciente de cada objeto:

- Cualquier cosa que se mueve sostenido en una dirección cuenta en pocos cuadros (medio segundo o así a 7 fps), ya sea un auto que cruza la vista en menos de un segundo o un camión que sale de una entrada. Los pasos de cada objeto se comparan con cuánto tambalea su propia caja, así que un objeto grande no tiene que viajar más que uno pequeño.
- Algo que avanza más lento de lo que tambalea su caja, una fracción de un paso caminando, cuenta una vez que su trayectoria mantuvo una línea sostenida durante un par de segundos. El tambaleo va y viene, así que nunca forma una línea.
- Cuánto tiene que avanzar un objeto crece con su tamaño, pero más lento que el tamaño mismo. Un camión grande no tiene que cruzar primero la mitad de su propio largo.
- Un objeto que entra por el borde de la imagen, o sale de detrás de un poste o un árbol, se juzga por el lado de su caja que está a la vista.
- Un objeto que va directo hacia la cámara o se aleja cuenta a medida que crece o se achica.
- La caja de un auto estacionado que cambia porque alguien pasa frente a él no cuenta.

La **Sensibilidad de movimiento** (solo Estándar) es **Normal** por defecto. **Alta** capta el movimiento antes y **Baja** ignora más tambaleo. Bajala en una cámara donde un auto estacionado o un arbusto que se mueve se reporta como en movimiento, y subila donde se pierden objetos lentos.

Una caja que solo cambia de forma, como la de una planta en maceta cuando el detector incluye las hojas un momento y no el siguiente, o la de un auto estacionado cuando algo pasa frente a él, no cuenta. El movimiento tiene que acumularse a través de los cuadros, no pasar en un salto.

**Legado** es la regla anterior: un objeto cuenta una vez que su centro se movió la mitad del tamaño de su caja en 2 segundos. Usala si Estándar se comporta mal en una cámara.

Un objeto que se movía y desaparece detrás de un árbol, un poste o un auto estacionado sigue siendo el mismo objeto cuando aparece más adelante en la misma línea dentro de unos 30 cuadros analizados (unos 5 segundos a 6 fps), así que se cuenta una vez y conserva una trayectoria. También tiene que ser el mismo tipo de objeto y un tamaño similar, y su color tiene que coincidir cuando ambos se pueden distinguir. Algo que vuelve a aparecer yendo en otra dirección, o después de más tiempo, es un objeto nuevo.

## Objetos en movimiento

La trayectoria de cada objeto en movimiento a través de la imagen se conserva con su evento, para el mapa de calor **Escena** en la página de Actividad.

**Objetos en movimiento** en **Configuración → Detección de IA** elige qué tipos de objeto pueden contar como en movimiento. Por defecto son **Personas**, **Vehículos** y **Animales**. Cualquier otra cosa igual se detecta, y se muestra como una caja inactiva con **Inactivo**, pero nunca cuenta como en movimiento, así que no puede iniciar una captura ni una alerta. Optá por otros objetos uno por uno en la lista **Otros objetos**: un paquete entregado suele aparecer como valija, mochila o bolso. Para un modelo personalizado, escribí sus propios nombres de objeto, separados por comas.

## Objetos ignorados

**Objetos ignorados** en **Configuración → Detección de IA** desactiva tipos enteros de objeto. Se descartan en cuanto el modelo los reporta, así que nunca reciben una caja, una captura, un evento ni una alerta. Usalo para cosas que el modelo sigue entendiendo mal en tus cámaras, como una plataforma que llama avión. Marcá categorías completas (**Personas**, **Vehículos**, **Animales** y **Otros objetos**) u objetos individuales de la lista. La ortografía de ambos modelos coincide, así que ignorar **airplane** también ignora **aeroplane**. Para un modelo personalizado, escribí sus propios nombres de objeto, separados por comas.

La página **Editar** de una cámara puede elegir su propia lista en lugar de la global: elegí **Elegir para esta cámara** en **Objetos ignorados**. No elegir nada ahí detecta todo en esa cámara, aun lo que ignora la lista global. Guardar reinicia la detección de esa cámara, lo que solo restablece el seguimiento.

## Jitter

El **umbral de jitter** es el movimiento más pequeño en píxeles que alguna vez cuenta, sea cual sea el tamaño del objeto. En el modo Legado, **Rechazo de jitter de objetos estacionarios** suaviza el tambaleo de un vehículo estacionado lejano; también puede retener como inactivo un objeto que se mueve de verdad lento, así que está desactivado por defecto. No aplica a Estándar, que maneja el tambaleo solo.

## Rostros

La detección de rostros busca el rostro de cada persona seguida y reconoce a las personas que nombraste. Viene apagada: activala en **Configuración → Detección de IA → Rostros**, o para una cámara con **Detección de rostros** en su página **Editar**. Solo funciona en cámaras con la detección de IA activa, porque busca rostros en las personas que esa detección sigue.

- **Un rostro por pasada.** Mientras se sigue a una persona, su rostro se mira algunas veces por segundo y solo se guarda la mejor vista: la más grande, la más nítida y la más de frente. Alguien que pasa detrás de un árbol y sale por el mismo recorrido sigue siendo una persona, con un rostro, y no una pila de rostros casi iguales.
- **Las instantáneas muestran el rostro.** Apenas se ve un rostro nítido, la instantánea de la persona se toma de ese cuadro, en resolución completa, y una toma posterior de su espalda ya no la reemplaza. Solo una vista mejor lo hace: un rostro reconocido le gana a uno desconocido, y después gana el rostro más nítido y más de frente.
- **Resolución completa.** Los cuadros de detección tienen solo unos 640 píxeles de ancho, muy pocos para un rostro a más de unos metros, así que una cámara con rostros activados también toma unos cuadros por segundo en resolución completa del mismo stream, solo para los rostros. Salen de la misma decodificación que la detección, así que el stream se sigue decodificando una sola vez. Los rostros necesitan píxeles: el stream **Principal**, o un substream de al menos 720p (**Stream de detección** en la página **Editar** de la cámara), funciona mejor.
- **Solo se conservan los rostros nítidos.** Un rostro demasiado chico, borroso o de perfil para reconocer a alguien se ignora: no se guarda, no se reconoce ni se usa para una instantánea. Dos opciones en **Configuración → Detección de IA → Rostros**, para todas las cámaras, fijan el límite. **Rostro más chico a conservar** va de 40 a 120 píxeles de alto (40 de forma predeterminada). **Nitidez mínima del rostro** (35% de forma predeterminada) pondera la nitidez, qué tan de frente está el rostro, su tamaño y qué tan seguro estaba el detector. Pasá el mouse sobre un rostro en las páginas **Personas** para ver su nitidez. Si todavía aparecen rostros poco nítidos, subila; si faltan rostros nítidos, bajala. Los rostros tienen que tener puntos de referencia ubicados como en un rostro (los ojos arriba de la nariz, la nariz arriba de la boca), para que la parte de atrás o de arriba de una cabeza no se tome por un rostro, y una **Confianza de la detección de rostros** del 75% de forma predeterminada. **Quitar rostros poco nítidos** en la página **Personas** elimina los rostros guardados por debajo de la confianza de detección actual, incluso los puestos a mano, y los rostros por debajo de la nitidez actual, salvo los puestos a mano y las imágenes elegidas.
- **Agrupamiento.** Los rostros parecidos se agrupan solos en personas, como hacen las apps de fotos. Un grupo empieza cuando se encuentran tres rostros parecidos (**Rostros para crear un grupo**), y **Distancia de agrupamiento** define qué tan parecidos tienen que ser.
- **Poner nombres.** La página **Personas** muestra cada grupo. Ponele un nombre, y esa persona se reconoce en todas las cámaras desde ese momento: en vivo, en las instantáneas, en la página Actividad y en las alertas. Cada nombre pertenece a una sola persona: si un grupo resulta ser alguien que ya tiene nombre, combinalo con esa persona en vez de ponerle el mismo nombre. **Agregar una persona desde una foto** le pone nombre a alguien incluso antes de que pase por una cámara. Para cambiar la imagen de una persona, abrí **Cambiar la imagen desde una instantánea** en su página y elegí una de las instantáneas en las que se la reconoció, o usá **Usar como imagen** debajo de uno de sus rostros.
- **Corregir errores.** Si una persona aparece en varios grupos (por ejemplo, uno de día y otro de noche con infrarrojo), combinalos: cada aspecto suyo pasa a contar como esa única persona. Cada persona guarda hasta 20 rostros de referencia, elegidos para cubrir sus distintos aspectos (hasta 40 en personas combinadas), para que se reconozca cada uno. En la página de una persona, marcá rostros para pasarlos a otra persona, o marcalos como **No es esta persona**: vuelven a los rostros sin asignar, donde podés pasarlos a la persona correcta, y el agrupamiento ya no los va a asignar a nadie. Los rostros de referencia de una persona dejan afuera las copias del mismo aspecto y los rostros distintos de todos los demás suyos, para que un rostro mal puesto no haga coincidir a desconocidos. **Quizás la misma persona** sugiere grupos para combinar.
- **Nombres en las capturas y el video en vivo.** Activá **Nombres en las capturas** para mostrar a quién se reconoció en cada captura y filtrar capturas por persona. En vivo, **Nombres** (al lado de En movimiento, Inactivo y Color) muestra el nombre de las personas reconocidas sobre su rostro.
- **Actividad.** En la página **Actividad**, marcá personas en **Personas** para ver solo cuándo y dónde se las vio. En **Escena**, **Mostrar sus recorridos** dibuja los recorridos sobre el mapa de calor. Los recorridos y el mapa de calor quedan después de que se borra la grabación, mientras dure el historial de actividad.
- **Quién puede verlo.** El permiso **Faces.View** muestra personas, nombres, insignias y su actividad. **Faces.Edit** les pone nombre, las combina, las mueve y las elimina. A quien no tiene Faces.View, el servidor le saca los nombres en lugar de solo ocultarlos. Poner nombres, combinar y eliminar queda registrado en el registro de auditoría.
- **Cuánto tiempo se guardan los rostros.** Los rostros se van con su grabación. **Conservar rostros desconocidos** guarda en cambio los rostros de personas que nadie nombró durante esa cantidad de días (0 los conserva mientras se conserve la grabación). Los rostros de referencia de una persona con nombre quedan hasta que la elimines. Las miniaturas de los rostros se guardan en la base de datos del servidor.
- **Máscaras de privacidad.** Un rostro dentro de un área de privacidad nunca se guarda.

El reconocimiento facial genera datos biométricos. En muchos lugares (la Ley 25.326 en Argentina, el RGPD en la UE y el Reino Unido, la BIPA de Illinois y otros), grabarlos requiere una base legal, aviso o consentimiento. Revisá qué se aplica en tu caso antes de activarlo, y mantené corto **Conservar rostros desconocidos**.

## Modelos de rostro

Hay dos modelos incluidos que se descargan del servidor la primera vez que un grabador los necesita (el servidor necesita acceso saliente a Hugging Face una vez, o copiá los archivos en su carpeta `detection-models`):

- **yunet** encuentra rostros: YuNet de OpenCV (licencia MIT), unos 230 KB, bastante rápido en una CPU.
- **auraface** los reconoce: AuraFace v1 de fal (Apache 2.0), un modelo tipo ArcFace con embeddings de 512 valores, unos 260 MB.

Para usar los tuyos, poné los archivos `.onnx` en `models/faces` en cada grabador, cada uno junto a un archivo `.json` con el mismo nombre, y escribí el nombre del modelo (el nombre del archivo sin `.onnx`) en **Modelos de rostro**. Para buffalo_l de InsightFace, son `det_10g.onnx` (un detector) y `w600k_r50.onnx` (un modelo de reconocimiento) de su `buffalo_l.zip`, con esto como `det_10g.json` y `w600k_r50.json`:

```json
{ "task": "face-detection", "decoder": "scrfd", "inputSize": 640 }
{ "task": "face-embedding", "embeddingModel": "buffalo_l-w600k_r50" }
```

Los modelos preentrenados de InsightFace tienen licencia solo para investigación no comercial, por eso LarisVMS nunca los descarga; confirmá antes que tu uso está permitido.

Podés cambiar el detector y el modelo de reconocimiento por separado. Un detector nuevo deja tal cual los rostros de referencia de todos, así que probalo primero. Los rostros de un modelo de reconocimiento no se pueden comparar con los de otro. Cuando guardás un modelo de reconocimiento nuevo, un grabador vuelve a reconocer con él los rostros de referencia de cada persona, así se conservan las personas. **Recalcular los rostros de referencia** lo vuelve a hacer a mano. Los rostros de referencia viejos se quedan, así que volver atrás no cuesta nada. En cuanto llega el primer rostro del modelo nuevo, los rostros sin agrupar se vuelven a reconocer con él y se reagrupan, así que rostros que no coincidían con nadie pueden coincidir ahora. No envían alertas de rostro.

## Backend externo

**Servicio HTTP externo** no corre ningún modelo en el nodo. Cada cuadro se envía a un servidor de inferencia que vos corrés, que devuelve cajas como JSON. Usalo para modelos que LarisVMS no incluye, o para nodos sin GPU. El seguimiento, las capturas, la línea de tiempo y la superposición en vivo funcionan igual.

El servicio debe exponer `POST /v1/detect`, `GET /v1/models` y `GET /healthz`. **Probar** verifica la conexión y carga la lista de modelos. La **clave de API** se envía como token Bearer. **Transporte**: JPEG funciona con cualquier servicio. Los modos YUV crudo y BGRA omiten la codificación JPEG pero usan 4–10× el ancho de banda, y solo funcionan si el modelo los anuncia.
