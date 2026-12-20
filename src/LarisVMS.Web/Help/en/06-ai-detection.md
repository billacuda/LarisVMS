# AI detection

Object detection on the node: models, hardware, thresholds, snapshots, and the external backend.

Each node can run real-time object detection on its cameras. Detected objects get live bounding boxes, a colored mark on the timeline, a badge on the live tile, and a cropped snapshot. A detection also counts as motion for Motion-mode recording. Detection runs in a separate process, so a GPU or driver problem never stops recording.

Turn it on per camera with **Watch this camera for objects**. Only **5–7 fps per camera** is needed for accurate detection, so cap the [frame rate](#thresholds) there to keep GPU load down. Global defaults are under **Settings → AI detection**. Nodes and cameras can override most of them.

## Hardware

One node package covers every machine. At startup, the vision service picks a backend for the hardware it finds:

| Hardware | Windows | Linux | Needs on the node |
|---|---|---|---|
| NVIDIA GPU | CUDA (falls back to DirectML) | CUDA (falls back to CPU) | CUDA 12 and cuDNN 9 (see the requirements below) |
| Intel GPU | OpenVINO (falls back to DirectML) | OpenVINO (falls back to CPU) | A current Intel graphics driver; on Linux, Intel's compute runtime (`intel-opencl-icd`) |
| AMD GPU | DirectML | CPU | A current GPU driver |
| No GPU | CPU | CPU | Nothing |

The node's edit page shows the detected accelerators, and its **Accelerator** setting can force one. Models are never bundled. A node fetches the built-in YOLOX models from the server, and other models go in `C:\ProgramData\LarisVMS\models` (Windows) or `/var/lib/larisvms/models` (Linux) on the node.

Debian 13 has no `intel-opencl-icd` package. Install the one from Intel's releases, with the steps on the release's page: [26.27.39122.11](https://github.com/intel/compute-runtime/releases/tag/26.27.39122.11) for 11th-gen Core (Tiger Lake), Arc, and newer, or [24.35.30872.36](https://github.com/intel/compute-runtime/releases/tag/24.35.30872.36) for older graphics. The Docker node image already has both.

NVIDIA requirements for the CUDA backend (ONNX Runtime 1.24, built with CUDA 12.8):

| | Linux | Windows |
|---|---|---|
| NVIDIA driver | 570.26 or newer | 570.65 or newer |
| CUDA | 12.8 or a newer 12.x | 12.8 or a newer 12.x |
| cuDNN | 9.x | 9.x |
| GPU | Turing (RTX 20 series, GTX 16 series) or newer; Pascal and Maxwell need cuDNN 9.10.2 or earlier | same |
| TensorRT (optional) | 10.x | 10.x |

The **Nodes** page warns when a node's NVIDIA driver is too old for CUDA. On Linux, install CUDA and cuDNN from NVIDIA's apt or dnf repository (`cuda-libraries-12-8` and `libcudnn9-cuda-12`); the node finds them through the system library path or `/usr/local/cuda/lib64`. GPU acceleration on Linux hasn't been tested on real hardware yet.

## AI accelerator modules

A node without a big GPU can run object detection on a dedicated AI chip instead. **Auto never picks one**: choose it under the node's **Accelerator** setting. The node's edit page lists the modules it found.

| Module | Platforms | Built-in model | Your own models | Install on the node |
|---|---|---|---|---|
| **Intel NPU** (Core Ultra) | Windows, Linux | YOLOX, as on a GPU | `.onnx` with a fixed input size | The Intel NPU driver (Linux: `intel-npu-driver`, kernel 6.3 or newer) |
| **Google Coral Edge TPU** (USB, PCIe, M.2) | Linux | SSDLite MobileDet (COCO, 320 px) | `*_edgetpu.tflite` | `libedgetpu1-std`; for PCIe/M.2 also `gasket-dkms` |
| **Hailo-8 / Hailo-8L** | Linux | none | `.hef` compiled for your chip | HailoRT 4.20 and `hailort-pcie-driver` (from Hailo's developer zone) |
| **Rockchip NPU** (experimental) | ARM64 boards | none | `.rknn` | `librknnrt`; needs an ARM64 node build, which doesn't exist yet |

- **What runs where.** On a Coral, Hailo, or Rockchip NPU, only object detection runs on the module. Faces run on the GPU the node would otherwise use, or the CPU. On the Intel NPU both run on the NPU.
- **Built-in model.** Only the Coral has one. It downloads from the server the first time, like YOLOX, from Google's Coral test data.
- **A model for the Hailo.** Download a HEF from the [Hailo Model Zoo](https://github.com/hailo-ai/hailo_model_zoo), compiled for your chip (Hailo-8 and 8L each need their own) and your HailoRT version. Put it in the models folder with a same-named `.json` sidecar. When it's the only one there, it's used without picking it. For YOLOv6n, `yolov6n.json` is `{ "decoder": "HailoNms", "inputSize": 640, "labels": "coco80" }`. Check the model's license: many Model Zoo models are under the GPL.
- **Whole frames only.** These chips take one fixed-size picture per call, so **Slice** fitting doesn't apply: they letterbox the whole frame.
- **Sharing.** One module serves all of the node's cameras, one frame at a time. A Coral does roughly 100 frames a second in total. When cameras ask for more than that, frames are dropped rather than delayed, and the node's log says so. Lower **Detection FPS** or move cameras to another node. The **Nodes** page shows the module next to the node, with how long frames wait for it.
- **Your own models.** Put the file in the models folder with a same-named `.json` sidecar, then choose **Custom model** and pick it:

```json
{ "decoder": "TfLiteSsd", "inputSize": 320, "labels": "coco90" }
```

`decoder` is `TfLiteSsd` (TFLite detection postprocess: SSD, EfficientDet-Lite), `Yolo` (YOLOv8/11 exports), `HailoNms` (a HEF with NMS on the chip) or `RknnYolo` (rknn_model_zoo YOLOv8). `labels` is `"coco80"`, `"coco90"` (TensorFlow's 90-slot COCO map), an array, or a `labelsFile` in the models folder. `channelOrder` is `"RGB"` (the default) or `"BGR"`.

**In Docker**, pass the device through (the lines are in `compose.node.yml`): `/dev/apex_0` for a Coral PCIe, the whole `/dev/bus/usb` for a Coral USB (it re-appears under a new address once its firmware loads), `/dev/hailo0` plus the host's HailoRT library for a Hailo, or `/dev/accel` for an Intel NPU. The node image already has the Coral runtime. On Linux packages, the node's user is added to the groups these devices use, and a rule for the Coral USB is installed.

Coral and Hailo support hasn't been tested on real hardware yet.

## Slow backend

If an NVIDIA node can't use CUDA, AI detection falls back to DirectML (the CPU on Linux), which runs several times slower. Fewer frames get analysed, the GPU runs hot, and fast objects such as passing cars can go undetected. The **Nodes** page then shows **⚠️ AI on DirectML** next to the node, with the reason, and Super Admins get a notification.

The usual cause is a missing cuDNN, or an NVIDIA driver older than CUDA 12.8 needs. On Windows, install the CUDA Toolkit 12.x and cuDNN 9.x for CUDA 12 on the node, from NVIDIA's cuDNN download or with `pip install nvidia-cudnn-cu12`. On Linux, install `cuda-libraries-12-8` and `libcudnn9-cuda-12` from NVIDIA's repository. The node finds them within 10 minutes (on Windows it copies them next to its AI backend) and restarts detection on CUDA.

## Model families

The model runs once per node and serves all of that node's cameras, so the model settings are per node, not per camera.

- **Auto / YOLOX**: the default. Fast, needs no letterboxing, and works well on low-power and non-NVIDIA GPUs. **YOLOX size** goes from Nano (fastest) to X (most accurate). Use Nano or Tiny on low-power machines and L or X on strong GPUs.
- **D-FINE**: experimental. Results can be unpredictable, and objects that straddle two tiles in Slice mode can be missed or duplicated. **Weights**: Obj2Coco knows 80 object types (small or medium), and Obj365 knows 365.
- **Custom**: any `.onnx` model dropped into the node's models folder. See [Custom models](#custom-models).

Changing the model restarts each camera's detection.

## TensorRT

**D-FINE TensorRT** only does something when the node has TensorRT enabled (`Vision:EnableTensorRt`) and the TensorRT 10.x SDK installed. **FP32** gives a safe speedup. **FP16** is fastest; if a camera's engine overflows at FP16, it rebuilds at FP32 automatically. The first start at each camera resolution takes several minutes to build the engine.

## Custom models

Drop an `.onnx` file into `C:\ProgramData\LarisVMS\models` (Windows) or `/var/lib/larisvms/models` (Linux) on the node; on Linux, make sure the larisvms account can read it. If the model's own metadata describes its decoder, input size, and labels, it just works. Otherwise add a `.json` file with the same name that supplies what's missing. **Refresh** lists every model the nodes found, and flags any whose metadata is incomplete. A model with a warning can be selected but won't run until the warning is fixed.

## Aspect fitting

How a camera's frame fits the model's square input:

- **Letterbox** (default): keeps proportions and pads with black bars.
- **Stretch**: squashes the frame to fill the square, which distorts shapes.
- **Slice**: cuts the frame into overlapping full-resolution squares. It's best for small or distant objects on wide cameras, but costs about 2× the work on a 16:9 camera. It needs GPU preprocessing, and turns that on automatically. On an Intel GPU (OpenVINO), use **Letterbox** instead: Slice runs each tile separately there and uses far more CPU and GPU.

**GPU frame preprocessing** moves colour conversion off the CPU and onto the GPU, which helps on nodes with many cameras.

## Thresholds

- **Confidence**: the minimum score for a detection to count. Lower catches more objects but adds false positives. Raise it on a camera that keeps misdetecting something.
- **IoU**: how much two boxes must overlap to be merged as one object.
- **Detection stream**: Sub is lighter; Main sees more detail.
- **Orientation**: some corridor-mounted cameras report a landscape stream but send portrait video. Set **Portrait** on those cameras so detection and snapshots aren't squashed.
- **Max detection frame rate**: frames per second per camera that reach the model. **5–7 fps is enough for accurate detection and tracking.** Higher rates add GPU load without improving results. 0 is no cap.

## Snapshots

Each tracked object gets a snapshot, cropped from its best frame.

- **Idle timeout**: how long an object can go unseen before its snapshot closes.
- **Report idle objects**: also report objects that are present but not moving, such as a parked car.
- **Snapshot motion accuracy**: closes a snapshot soon after its object leaves, so a later object of the same type isn't merged into it. **Departure grace** is how long to wait. If it's too short, an object that pauses gets split into two snapshots.
- **Snapshot crop margin**: extra room around the object, as a percentage of its box.

Several objects of the same type in one snapshot show as a count (×2). Each one is also kept separately with its own colors and speed.

## Object colors

Each tracked object's color is read from its clearest frame: one color for vehicles, animals, and other objects, and shirt and pants colors for people. Snapshots show a badge for each, painted in that color, and the **Color**, **Shirt**, and **Pants** sections of the Snapshots filter narrow results to the colors you tick. Detection alerts can filter by color too.

Colors come from the picture, not the model, so they work with any detector. The colors just outside the box are sampled as well and set aside, so the lawn around a dog or the road around a car doesn't win. They're still best-effort guesses: busy scenes, overlapping objects, and lighting can all give the wrong color. Lighting matters most: shade, headlights, and white balance shift colors, and a light gray car may read as silver or white. While a camera is in black-and-white night (IR) mode no colors are recorded. Turn it off with **Object colors** under **Settings → AI detection**.

## Speed traps

A speed trap times objects between two lines across a road. On the camera's **Speed traps** page (from **Cameras → Edit**), click **New speed trap**, click the two ends of line **A**, then the two ends of line **B**, and enter the real distance between the lines, measured along the road. Every tracked object that crosses both lines gets a speed, shown on its live box and its snapshot. **Direction** times both ways by default; choose **A to B only** or **B to A only** to time one lane of a two-way road. **Speed units** (km/h or mph) are under **Settings → AI detection**.

An object a trap times is recorded as moving even if it otherwise looks still, such as a vehicle driving straight toward the camera. The timing uses the bottom middle of each box, where the object touches the ground, so draw the lines on the road surface. For a good reading:

- Draw the lines across the direction of travel, on flat ground, and as far apart as the view allows while objects stay clearly in view.
- Measure the distance carefully: pace it out, or use a map's measuring tool.
- Check it once with a vehicle driven past at a known speed, and adjust the distance if the reading is off.

Readings are estimates. The camera's detection frame rate limits how precisely a crossing is timed, so short traps and fast vehicles are least accurate. Saving a trap restarts the camera's AI detection.

A trap can have a **speed limit** (optional). Speeds over it are shown in red and counted separately in the speed heatmap.

Measured speeds show up in several places:

- **Live view**: on each object's box while it's in view.
- **Snapshots**: a ⏱ badge on the card, and a **Speed** filter ("at or over") in the filter list.
- **Playback**: a tick on the timeline at each measurement (red when over the limit; hover for details), and a badge over the video while the object is on screen.
- **Dashboard**: the **Speed log** widget shows the latest measurements. Click its title for the full log, with sorting, filtering, and CSV download.
- **Activity**: switch to **Speeds** for a heatmap of average speed, top speed, number over the limit, or number measured, by day and hour. History is kept as long as the activity history, long after the footage is gone.
- **Alerts**: a "Speed over a limit" rule.

## Movement

Snapshots, alerts, and the live **Moving** boxes only count objects that are going somewhere. A detector's box wobbles a little from frame to frame even around a parked car, so a few pixels of change isn't enough. **Movement detection** under **Settings → AI detection**, or per camera on **Cameras → Edit**, decides how this is judged.

**Standard** (the default) looks at the shape of each object's recent path:

- Anything that moves steadily in one direction counts within a few frames (half a second or so at 7 fps), whether it's a car crossing the view in under a second or a truck pulling out of a driveway. Each object's steps are compared with how much its own box wobbles, so a large object doesn't have to travel further than a small one.
- Something creeping more slowly than its box wobbles, a fraction of a walking pace, counts once its path has kept to a steady line for a couple of seconds. Wobble goes back and forth, so it never builds a line.
- How far an object has to go grows with its size, but more slowly than the size itself. A large truck doesn't have to cross half its own length first.
- An object coming in at the edge of the picture, or out from behind a pole or a tree, is judged by the side of its box that is in view.
- An object driving straight toward or away from the camera counts as it grows or shrinks.
- A parked car's box changing as someone walks in front of it doesn't count.

**Movement sensitivity** (Standard only) is **Normal** by default. **High** picks up movement sooner and **Low** ignores more wobble. Lower it on a camera where a parked car or a swaying bush is reported as moving, and raise it where slow objects are missed.

A box that just changes shape, like a potted plant's when the detector includes the leaves one moment and not the next, or a parked car's as something passes in front of it, doesn't count. Movement has to build up across the frames, not happen in one jump.

**Legacy** is the earlier rule: an object counts once its centre has moved half its box's size within 2 seconds. Use it if Standard misbehaves on a camera.

An object that was moving and goes out of sight behind a tree, a post, or a parked car stays the same object when it comes out further along the same line within about 30 analysed frames (around 5 seconds at 6 fps), so it's counted once and keeps one path. It also has to be the same kind of object and a similar size, and its color has to match when both can be told. Something that comes back out going a different way, or after longer, is a new object.

## Moving objects

Each moving object's path through the picture is kept with its event, for the **Scene** heatmap on the Activity page.

**Moving objects** under **Settings → AI detection** chooses which kinds of object can count as moving. By default that's **People**, **Vehicles**, and **Animals**. Anything else is still detected, and shows as an idle box with **Idle** on, but never counts as moving, so it can't start a snapshot or an alert. Opt in to other objects one by one in the **Other objects** list: a delivered package usually shows up as a suitcase, backpack, or handbag. For a custom model, type its own object names, separated by commas.

## Ignored objects

**Ignored objects** under **Settings → AI detection** switches kinds of object off entirely. They're dropped as soon as the model reports them, so they never get a box, a snapshot, an event, or an alert. Use it for things the model keeps getting wrong on your cameras, like a deck it calls an airplane. Tick whole categories (**People**, **Vehicles**, **Animals**, and **Other objects**) or single objects from the list. Either model's spelling matches, so ignoring **airplane** also ignores **aeroplane**. For a custom model, type its own object names, separated by commas.

A camera's **Edit** page can choose its own list instead of the global one: pick **Choose for this camera** under **Ignored objects**. Choosing nothing there detects everything on that camera, even what the global list ignores. Saving restarts that camera's detection, which only resets tracking.

## Jitter

The **jitter threshold** is the smallest movement in pixels that ever counts, whatever the object's size. In Legacy mode, **Stationary-object jitter rejection** smooths out a distant parked vehicle's wobble; it can also hold a genuinely slow-moving object as idle, so it's off by default. It doesn't apply to Standard, which handles wobble itself.

## Faces

Face detection looks for the face of each tracked person and recognizes the people you've named. It's off by default: turn it on under **Settings → AI detection → Faces**, or for one camera with **Face detection** on its **Edit** page. It only runs on cameras with AI detection on, because it looks for faces on the people that detection tracks.

- **One face per pass.** While a person is tracked, their face is looked at a few times a second and only the best look is kept: the largest, sharpest, most front-on one. Someone who walks behind a tree and comes back out on the same path is still one person, with one face, not a pile of near-identical ones.
- **Snapshots show the face.** Once a clear face is seen, the person's snapshot is taken from that frame, at full resolution, and a later shot of their back no longer replaces it. Only a better look does: a recognized face beats an unknown one, then the sharper, more front-on face wins.
- **Full resolution.** The detection frames are only about 640 pixels across, too small for a face more than a few meters away, so a camera with faces on also takes full-resolution frames from the same stream a few times a second, just for faces. They're split off the same decode as detection, so the stream is still decoded only once. Faces need pixels: the **Main** stream, or a sub stream of at least 720p (**Detection stream** on the camera's **Edit** page), works best.
- **Only clear faces are kept.** A face too small, blurry, or side-on to recognize anyone by is ignored: it isn't saved, recognized, or used for a snapshot. Two settings under **Settings → AI detection → Faces**, for all cameras, set the bar. **Smallest face to keep** is 40 to 120 pixels tall (40 by default). **Minimum face clarity** (35% by default) weighs sharpness, how front-on the face is, its size, and how sure the detector was. Hover over a face on the **People** pages to see its clarity. If unclear faces still show up, raise it; if clear ones are missed, lower it. Faces need landmarks laid out like a face (eyes above the nose, the nose above the mouth), so the back or top of a head isn't taken for one, and a **Face detection confidence** of 75% by default. **Remove unclear faces** on the **People** page deletes saved faces below the current detection confidence, even ones you placed by hand, and faces below the current clarity, except ones you placed by hand and chosen pictures.
- **Grouping.** Faces that look alike are grouped into people automatically, the way photo apps do it. A group starts once three alike faces are found (**Faces to start a group**), and **Grouping distance** sets how alike they have to be.
- **Naming.** The **People** page shows every group. Give one a name, and that person is recognized on every camera from then on: live, in snapshots, on the Activity page, and in alerts. Each name belongs to one person: if a group turns out to be someone already named, merge it into them instead of giving it the same name. **Add a person from a photo** names someone before they ever walk past a camera. To change a person's picture, open **Change picture from a snapshot** on their page and pick one of the snapshots they were recognized in, or use **Use as picture** under any of their faces.
- **Fixing mistakes.** If one person shows up as several groups (say, one by day and one at night under infrared), merge them: every look of theirs then counts as that one person. Each person keeps up to 20 reference faces, chosen to cover their different looks (merged people keep up to 40), so any of those looks is recognized. On a person's page, tick faces to move them to someone else, or mark them **Not this person**: they go back to the unassigned faces, where you can move them to the right person, and grouping won't put them on anyone again. A person's reference faces leave out copies of the same look and faces unlike any of their others, so one wrongly placed face doesn't make strangers match them. **Possibly the same person** suggests groups to merge.
- **Names on snapshots and live video.** Turn on **Names on snapshots** to show who was recognized on each snapshot, and filter snapshots by person. In live view, **Names** (next to Moving, Idle, and Color) labels recognized people over their faces.
- **Activity.** On the **Activity** page, tick people under **People** to see only when and where they were seen. On **Scene**, **Show their paths** draws the paths they walked over the heatmap. The paths and the heatmap stay after the footage is gone, as long as the activity history.
- **Who can see it.** The **Faces.View** permission shows people, names, badges, and their activity. **Faces.Edit** names, merges, moves, and deletes them. Names are removed on the server for anyone without Faces.View, not just hidden. Naming, merging, and deleting are written to the audit log.
- **How long faces are kept.** Faces go with their footage. **Keep unknown faces** keeps the faces of people nobody has named for that many days instead (0 keeps them as long as the footage). A named person's reference faces stay until you delete the person. Face thumbnails are stored in the server's database.
- **Privacy masks.** A face inside a privacy area is never kept.

Face recognition is biometric data. In many places (the GDPR in the EU and UK, Illinois' BIPA, and others) recording it needs a lawful basis, notice, or consent. Check what applies to you before turning it on, and keep **Keep unknown faces** short.

## Face models

Two models are built in and download from the server the first time a recorder needs them (the server needs outbound access to Hugging Face once, or copy the files into its `detection-models` folder):

- **yunet** finds faces: OpenCV's YuNet (MIT license), about 230 KB, fast enough on a CPU.
- **auraface** recognizes them: fal's AuraFace v1 (Apache 2.0), an ArcFace-style model with 512-value embeddings, about 260 MB.

To use your own, put the `.onnx` files in `models/faces` on each recorder, each next to a same-named `.json` file, and type the model's name (the file name without `.onnx`) under **Face models**. For InsightFace's buffalo_l, that's `det_10g.onnx` (a detector) and `w600k_r50.onnx` (a recognizer) from its `buffalo_l.zip`, with these as `det_10g.json` and `w600k_r50.json`:

```json
{ "task": "face-detection", "decoder": "scrfd", "inputSize": 640 }
{ "task": "face-embedding", "embeddingModel": "buffalo_l-w600k_r50" }
```

InsightFace's pretrained models are licensed for non-commercial research only, so LarisVMS never downloads them; check that your use is allowed first.

You can change the detector and the recognizer separately. A new detector keeps everyone's reference faces as they are, so try it first. Faces from one recognizer can't be compared with another's. When you save a new recognizer, a recorder recognizes each person's reference faces again with it, so people carry over. **Re-embed reference faces** runs that again by hand. The old reference faces stay, so switching back costs nothing. Once the first face from the new recognizer arrives, the ungrouped faces are recognized again with it and grouped again, so faces that matched nobody before can match now. They don't send face alerts.

## External backend

**External HTTP service** runs no model on the node. Each frame is sent to an inference server you run, which returns boxes as JSON. Use it for models LarisVMS doesn't bundle, or for nodes without a GPU. Tracking, snapshots, the timeline, and the live overlay work the same way.

The service must expose `POST /v1/detect`, `GET /v1/models`, and `GET /healthz`. **Test** checks the connection and loads the model list. The **API key** is sent as a Bearer token. **Transport**: JPEG works with any service. The raw YUV and BGRA modes skip JPEG encoding but use 4–10× the bandwidth, and only work if the model advertises them.
