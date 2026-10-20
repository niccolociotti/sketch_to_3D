# Progetto-CG

API Flask per generare immagini, fare editing guidato da maschera, segmentare immagini con SAM2 e produrre una mesh 3D da una singola immagine. Il progetto è organizzato come un backend che espone endpoint REST e delega il lavoro pesante a servizi separati in `services/`.

## Cosa fa il progetto

Il backend espone quattro funzionalità principali:

- generazione immagine da prompt
- generazione 2D da sketch con SDXL e ControlNet Scribble
- editing/inpainting su immagine con maschera
- editing con FLUX.1 Fill in una rotta dedicata
- segmentazione immagine con SAM2
- generazione 3D da immagine con TRELLIS.2
- ricostruzione di una mesh da linee 3D disegnate in VR con NeuralSketch2Surf
- smoothing della mesh ricostruita con controllo fedeltà verso lo sketch
- texturing della mesh VR con Hunyuan3D-Paint e immagine di riferimento, anche generata da Z-Image

L’app salva tutti i risultati nella cartella `runs/`, organizzata per sessione.

## Struttura del progetto

- `app.py`: entrypoint Flask e definizione delle rotte
- `services/`: logica dei singoli moduli AI
- `utils/storage.py`: gestione delle directory di output e salvataggio file base64
- `runs/`: output generati durante l’esecuzione
- `models/`: cache e pesi locali
- `checkpoints/`: checkpoint locali, inclusi i pesi SAM2
- `ComfyUI/`: copia locale di ComfyUI usata dai servizi basati su nodi
- `trellis_hf/`: supporto e risorse per TRELLIS.2
- `services/neural_sketch_service.py`: conversione degli stroke VR in OBJ e avvio di NeuralSketch2Surf
- `services/neural_sketch_smoothing.py`: smoothing base usato per impostazione predefinita dalla rotta `/smooth-sketch-mesh`
- `services/neural_sketch_smoothing_safe.py`: variante conservativa selezionabile con `smoothing_method: "custom"`; limita gli spostamenti e mantiene le facce originali

## Flusso dell’app

All’avvio, `app.py`:

1. carica una `.env` se presente nella root del progetto
2. configura alcune variabili d’ambiente di default per TRELLIS.2 e Hugging Face
3. crea l’app Flask
4. inizializza i servizi
5. prova a caricare i modelli principali all’avvio

Le risposte includono header CORS aperti, quindi il backend è pensato per essere chiamato anche da una UI separata.

## Rotte disponibili

### `GET /health`

Endpoint di controllo stato.

Risposta tipica:

```json
{"status": "ok"}
```

### `GET /files/<path>`

Espone i file salvati sotto `runs/` tramite URL pubblico.

### `POST /generate-image`

Genera una nuova immagine a partire da un prompt.

Campi principali:

- `prompt` obbligatorio
- `negative_prompt` opzionale
- `width`, `height` opzionali
- `steps`, `cfg`, `seed` opzionali

Output:

- `image_path`
- `image_url`

### `POST /sketch-to-2d`

Genera un’immagine 2D da uno sketch usando SDXL e ControlNet Scribble nel **processo Flask**, tramite i nodi base della copia locale di ComfyUI. Non occorre avviare il server HTTP di ComfyUI né installare `ETN_LoadImageBase64`, `AIO_Preprocessor` o `ScribblePreprocessor`: il servizio prepara la mappa Scribble in Python. Il workflow è adattato da [Sobnt/sketch-to-3d-sdxl-trellis2](https://github.com/Sobnt/sketch-to-3d-sdxl-trellis2/blob/main/SDXL/app_sdxl.py); il preprocessing Scribble è una semplice sogliatura delle linee scure, quindi i risultati possono differire da quelli originali.

Servono comunque due file di pesi visibili a ComfyUI: un checkpoint SDXL Base in `ComfyUI/models/checkpoints/` e un ControlNet Scribble compatibile con SDXL in `ComfyUI/models/controlnet/`. I nomi predefiniti sono `sdxl-base-1.0.safetensors` e `sdxl_scribble_controlnet.safetensors`; si possono cambiare con `SDXL_CHECKPOINT` e `SDXL_SCRIBBLE_CONTROLNET`. I file non sono inclusi nel progetto. `sdxl_inpainting.safetensors` e il ControlNet Qwen già presenti non sono i modelli richiesti da questa rotta.

Input JSON: `sketch_base64` (anche data URL; sono accettati `image_base64` e `image`), `prompt` e facoltativamente `session_id`, `strength` (default 0.85), `start_percent` (0), `end_percent` (0.9), `steps` (20), `cfg` (7), `seed` (0, casuale) e `return_base64` (false). Il prompt descrive solo l’oggetto: il service rimuove automaticamente lo sfondo generato con U2Net via `onnxruntime` e salva il risultato come normale PNG RGB su bianco uniforme. Il modello di rimozione può essere scaricato al primo utilizzo; in un container senza rete va preparato in anticipo. `magic_enrich: true` non è supportato senza Ollama.

Output: `image_path`, `image_url`, `prompt_usato` e, se richiesto, `image_base64`. `image_path` può essere passato a `/generate-3d` oppure `/edit-image`. Ogni richiesta salva nella stessa cartella di sessione anche lo sketch ricevuto (`sketch_path`/`sketch_url`), lo sketch ritagliato e centrato (`prepared_sketch_path`/`prepared_sketch_url`), la mappa binaria inviata a ControlNet (`control_map_path`/`control_map_url`) e un JSON con prompt, seed, modello e parametri (`metadata_path`/`metadata_url`). I file della stessa richiesta condividono un identificatore nel nome, così puoi confrontarli anche se riusi `session_id`.

```bash
curl -X POST http://localhost:8081/sketch-to-2d \
  -H "Content-Type: application/json" \
  -d "{\"session_id\":\"test\",\"prompt\":\"a wooden chair\",\"sketch_base64\":\"$(base64 -w0 sketch.png)\"}"
```

### `POST /edit-image`

Fa inpainting partendo da un’immagine e da una maschera.

Campi principali:

- `image_path` obbligatorio
- `prompt` obbligatorio
- `mask_path` oppure `mask_base64`
- `negative_prompt` opzionale
- `steps`, `cfg`, `denoise` opzionali
- `grow_mask_by`, `mask_blur`, `mask_threshold` opzionali
- `invert_mask` opzionale

Output:

- `edited_image_path`
- `edited_image_url`

### `POST /edit-image-flux`

Esegue inpainting con FLUX.1 Fill in una rotta separata da `/edit-image`.
Richiede `image_path`, `prompt` e `mask_path` oppure `mask_base64`.
La maschera bianca indica i pixel da modificare; il risultato finale copia
dall'immagine originale tutti i pixel fuori dalla maschera.

Parametri opzionali: `session_id`, `steps` (default 40), `guidance_scale`
(default 30), `seed` (0 = casuale), `mask_threshold` (default 128),
`grow_mask_by` (default 0) e `invert_mask` (default false). Il backend espande
automaticamente i prompt di massimo 5 parole con istruzioni generiche per
rifinire l'area selezionata, indipendentemente dall'oggetto. Se la maschera non
copre i bordi da modificare, impostare `grow_mask_by` (in pixel); per esempio
`8` nella prova con il manico della tazza. Un valore troppo alto può modificare
anche parti vicine.
Immagine e maschera devono avere le stesse dimensioni; larghezza e altezza
devono essere multiple di 16.

La risposta include `edited_image_path` e `edited_image_url`, oltre a
`raw_image_path`, `mask_used_path`, i rispettivi URL, il `seed` usato,
`prompt_used` e `grow_mask_by` effettivo.
I tre PNG vengono salvati sotto `runs/<session_id>/`.

Esempio con le lenti degli occhiali:

```bash
curl -X POST http://localhost:8081/edit-image-flux \
  -H "Content-Type: application/json" \
  -d '{
    "session_id": "flux-glasses",
    "image_path": "/app/Progetto-CG/runs/test/sketch2d_71bdf48699cb4a89a2efd92d434965e7.png",
    "mask_path": "/app/Progetto-CG/runs/test/mask.png",
    "prompt": "Change only the two lenses into dark smoky gray sunglass lenses. Preserve the exact gold frame, lens shapes, perspective, lighting and white background."
  }'
```

Il modello viene caricato durante la richiesta e scaricato dalla memoria al
termine. La cache predefinita è `../flux-fill-test/hf-cache` rispetto alla root
del progetto, così riusa i pesi della prova isolata. Imposta `FLUX_FILL_HF_HOME`
per cambiarla. Per il download iniziale, l'account Hugging Face deve avere
accesso a `black-forest-labs/FLUX.1-Fill-dev` e il token deve essere presente
in `<FLUX_FILL_HF_HOME>/token` oppure in `HF_TOKEN`. Il modello si può cambiare
con `FLUX_FILL_MODEL_ID`.

### `POST /segment-image`

Segmenta una zona dell’immagine con SAM2 partendo da un punto.

Campi principali:

- `image_path` oppure `image_base64`
- `points` oppure `x` e `y`
- `box` opzionale
- `multimask_output` opzionale
- `mask_index` opzionale
- `grow_mask_by`, `mask_blur`opzionali
- `invert_mask` opzionale
- `coordinates_normalized` opzionale

Output:

- `mask_path`
- `mask_url`
- `score`
- `selected_mask_index`

### `POST /generate-3d`

Genera un modello 3D da una singola immagine con TRELLIS.2.

Campi principali:

- `image_path` obbligatorio
- `prompt` opzionale
- `session_id` opzionale

Output:

- `model3d_path`
- `model3d_url`

### `POST /sketch-3d-to-mesh`

Ricostruisce una mesh OBJ da polilinee 3D usando [NeuralSketch2Surf](https://github.com/Hongsheng-Y/NeuralSketch2Surf). Il client VR deve inviare le posizioni 3D dei punti di ogni stroke nello **stesso sistema di coordinate**; non servono normali o orientamento degli stroke. Il metodo è progettato per superfici chiuse. La chiamata è sincrona e usa lo stesso lock GPU delle altre rotte.

Input JSON: esattamente uno fra `strokes` (lista di polilinee, ognuna con almeno due punti), `obj_text` e `obj_base64`. Ogni punto può essere `[x,y,z]` oppure `{ "x": ..., "y": ..., "z": ... }`. Ogni polilinea può anche essere `{ "points": [...] }`, formato comodo per `JsonUtility` di Unity. Si può anche inviare un file OBJ come campo `file` in `multipart/form-data`. L'OBJ deve contenere `v` e `l`; gli elementi `f` non sono usati da questa rotta. Campi facoltativi: `session_id`, `threshold` (default `0.6`), `margin` (default `1.2`). Una soglia più alta può eliminare dettagli e, su sketch troppo radi, impedire la ricostruzione.

```bash
curl -X POST http://localhost:8081/sketch-3d-to-mesh \
  -H 'Content-Type: application/json' \
  -d '{"session_id":"vr-demo","strokes":[[[0,0,0],[1,0,0],[1,1,0]],[[0,0,1],[1,0,1],[1,1,1]]],"threshold":0.6}'
```

Risposta: `model3d_path`, `model3d_url` (mesh OBJ), `sketch_path`, `sketch_url` (OBJ inviato al modello), `data_path`, `data_url` (griglia di probabilità e metadati `.npz`). Tutti i file sono sotto `runs/<session_id>/`; il client può scaricare la mesh tramite `model3d_url`, come per `/generate-3d`. Ogni richiesta crea una sottocartella distinta per evitare sovrascritture.

La copia locale usa `inference_onnx.py` e `checkpoints/S2V-Net.onnx`. La rotta richiede il provider CUDA: se ONNX Runtime non riesce ad attivarlo, restituisce un errore invece di eseguire l'inferenza sulla CPU. Configurare nel `.env` o nell'ambiente del **processo Flask** i percorsi visibili nel container:

```text
NEURALSKETCH2SURF_PATH=/app/Progetto-CG/NeuralSketch2Surf
NEURALSKETCH2SURF_PYTHON=/usr/bin/python
NEURALSKETCH2SURF_MODEL_PATH=/app/Progetto-CG/NeuralSketch2Surf/checkpoints/S2V-Net.onnx
NEURALSKETCH2SURF_PYTHONPATH=/app/Progetto-CG/.local-deps/onnxruntime-gpu
NEURALSKETCH2SURF_LIBRARY_PATH=/usr/local/lib/python3.10/dist-packages/nvidia/cudnn/lib
NEURALSKETCH2SURF_TIMEOUT=180
```

`onnxruntime-gpu==1.20.2` è installato in `.local-deps/onnxruntime-gpu` per non sostituire `onnxruntime` usato dal resto del backend. Il service aggiunge questa cartella a `PYTHONPATH` e la libreria cuDNN già presente con PyTorch a `LD_LIBRARY_PATH` nel solo subprocess ONNX. Se il container viene ricreato ma la cartella del progetto resta montata, il pacchetto isolato rimane disponibile. La copia di `inference.py` carica il modulo di training solo per i checkpoint `.ckpt`, così `inference_onnx.py` può riutilizzarne la voxelizzazione senza installare MONAI o PyTorch Lightning. La rotta libera la memoria GPU occupata da TRELLIS e ComfyUI prima dell'inferenza; la successiva richiesta `/generate-3d` ricarica TRELLIS. Il servizio avvia un processo per richiesta.

### `POST /smooth-sketch-mesh`

Applica senza finestra Polyscope la logica di `NeuralSketch2Surf/smooth.py` alla mesh generata dalla rotta precedente. Input JSON: `model3d_path` ricevuto da `/sketch-3d-to-mesh` e `fidelity` tra `0` (più liscio) e `1` (più aderente allo sketch, default `0.4`). Il parametro facoltativo `smoothing_method` accetta `"base"` (predefinito) o `"custom"` (variante conservativa). Lo sketch originale viene ritrovato nella stessa cartella della richiesta. Il risultato è una **nuova** mesh OBJ `sketch_smooth_<id>.obj` nella cartella `result/`; la mesh `sketch_recon.obj` resta disponibile.

```bash
curl -X POST http://localhost:8081/smooth-sketch-mesh \
  -H 'Content-Type: application/json' \
  -d '{"model3d_path":"/app/Progetto-CG/runs/test/neural_sketch_<id>/result/sketch_recon.obj","fidelity":0.4}'
```

La risposta contiene `model3d_path`, `model3d_url` e `smoothing_method`. Nel client Unity conserva il `model3d_path` della prima risposta, richiama questa rotta quando l'utente rilascia lo slider e carica l'OBJ dal nuovo `model3d_url`. Per scegliere in futuro l'altra variante, aggiungi `"smoothing_method":"custom"` al JSON della stessa richiesta; senza questo campo viene usato il metodo base. Tieni il GameObject della mesh separato dai GameObject degli stroke: cancellare le linee deve agire solo sugli stroke. La variante `custom` combina Taubin con uno smoothing Laplaciano più forte quando `fidelity` si avvicina a 0, limita lo spostamento e conserva le facce originali. Il metodo base segue invece la logica di `NeuralSketch2Surf/smooth.py`. Il posizionamento e la rotazione restano sotto il controllo di Unity.

### `POST /texture-sketch-mesh`

Applica [Hunyuan3D-Paint 2.1](https://github.com/Tencent-Hunyuan/Hunyuan3D-2.1) a una mesh OBJ o GLB già presente in `runs/`. Richiede `model3d_path` e **uno solo** fra `image_path` (immagine già su server in `runs/`), `image_base64` e `prompt` (genera prima una reference con Z-Image). La risposta contiene `model3d_path`, `model3d_url` del nuovo GLB, `image_path`, `image_url` della reference e `prepared_image_path`, `prepared_image_url` della versione senza sfondo. Ogni chiamata crea `texture_<id>/textured.glb` accanto alla mesh di partenza e non sovrascrive l'originale. Il GLB contiene le mappe PBR di colore, rugosità e metallicità.

Per il flusso con conferma dell'utente, le due chiamate restano separate:

1. Invia il prompt a `POST /generate-image`. La risposta contiene `image_url` per mostrare l'anteprima e `image_path` da conservare.
2. Se l'utente conferma, invia `model3d_path` della mesh VR e l'`image_path` ricevuto a `POST /texture-sketch-mesh`. Se annulla, non inviare alcuna seconda richiesta.
3. La risposta della seconda chiamata contiene `model3d_url` del GLB texturizzato. L'immagine è già salvata sul server: non occorre ricaricarla in base64.

Esempio delle richieste in sequenza:

```json
POST /generate-image
{"session_id":"vr-demo","prompt":"a red ceramic vase with blue floral decoration, front view"}

POST /texture-sketch-mesh
{"model3d_path":"/app/Progetto-CG/runs/vr-demo/neural_sketch_<id>/result/sketch_recon.obj","image_path":"/app/Progetto-CG/runs/vr-demo/generated_<seed>.png"}
```

I valori della seconda richiesta vanno presi dalle risposte effettive di `/sketch-3d-to-mesh` e `/generate-image`. Il `session_id` aiuta a organizzare i file, ma le due rotte si collegano tramite i percorsi restituiti, non tramite il nome della sessione.

Prima prova con un'immagine già generata:

```bash
curl -X POST http://localhost:8081/texture-sketch-mesh \
  -H 'Content-Type: application/json' \
  -d '{"model3d_path":"/app/Progetto-CG/runs/test/neural_sketch_<id>/result/sketch_recon.obj","image_path":"/app/Progetto-CG/runs/test/generated_<seed>.png"}'
```

Per creare la reference nella stessa richiesta, sostituire `image_path` con un `prompt`, per esempio `"a red ceramic vase with blue floral decoration, front view"`. Il `model3d_url` si può scaricare in Unity e caricare come GLB. La pipeline crea UV e texture; la rappresentazione dei vertici può cambiare per le cuciture UV. Conviene fornire una reference che mostri lo stesso oggetto e la stessa vista della mesh.

La rotta chiama `services/hunyuan21_texture_service.py` e `scripts/hunyuan21_texture_runner.py`. Usa il modello paint della repo locale `Hunyuan3D-2.1/` in un subprocess Python; le dipendenze aggiuntive sono isolate in `.local-deps/hunyuan21/` e i pesi sono salvati sotto `models/hunyuan21_hf/`. Per le immagini RGB rimuove lo sfondo tramite U2Net ONNX in `models/u2net/u2net.onnx` (sovrascrivibile con `U2NET_HOME`); le PNG con trasparenza sono usate direttamente. La pipeline non rimodella la mesh; crea UV e mappe PBR, poi esporta il GLB senza dipendere da Blender. I moduli CUDA compilati sono nella repo 2.1. La precedente implementazione 2.0 rimane intatta in `services/hunyuan_texture_service.py` e `scripts/hunyuan_texture_runner.py`: per riattivarla, in `app.py` importa `texture_mesh` dal servizio 2.0 e usalo nella rotta al posto di `texture_mesh_21`.

## Flusso di funzionamento

Il flusso tipico è questo:

1. generazione di un’immagine
2. Creazione una maschera con `segment-image`
3. Il risultato viene passato come `mask_path` o `mask_base64` a `edit-image`
4. il servizio di inpaint modifica solo l’area mascherata

Nel progetto attuale l’editing usa `services/edit_service2.py`, che combina ComfyUI e un pipeline di inpainting con maschera precisa e blending finale.

## Come funziona la generazione 3D

`services/model3d_service.py` usa TRELLIS.2.

Il servizio prova a trovare una copia locale di TRELLIS.2 e, se presente, preferisce quella rispetto al download da Hugging Face. Usa anche una cache locale sotto `models/trellis_cache`.

Le richieste che usano la GPU vengono eseguite una alla volta. Prima del 3D, il service scarica dalla GPU i modelli ComfyUI usati da sketch, generazione immagine e inpainting; prima dell’export GLB libera la cache CUDA e registra la VRAM disponibile nel log. Inpainting e generazione da prompt riutilizzano gli stessi pesi Z-Image. Se l’export esaurisce ancora la VRAM, puoi provare `TRELLIS2_REMESH=0` nella `.env`: evita il remeshing CuMesh, ma può cambiare la topologia e la qualità della mesh.

## Requisiti

Le dipendenze principali sono elencate in `requirements.txt`.

## Installazione

Il progetto lo avvio dentro un container Docker già predisposto.

Da host:

```bash
docker restart cg2026-gr4-GPU1
docker exec -it cg2026-gr4-GPU1 bash
```

Dentro il container, dalla root del progetto:

```bash
cd /app/Progetto-CG
pip install --upgrade pip
pip install -r requirements.txt
```

Se il container è già configurato con CUDA, non serve creare un virtualenv locale: basta lavorare dentro il container stesso.

## File e cartelle necessari

Assicurati che esistano o siano configurati correttamente:

- `/app/Progetto-CG/checkpoints/sam2.1_hiera_base_plus.pt`
- la copia locale di ComfyUI montata nel container
- la copia locale di TRELLIS.2, se vuoi usare la generazione 3D
- una cartella `/app/Progetto-CG/models/trellis_cache/` per la cache Hugging Face/TRELLIS

## Configurazione

Le variabili d’ambiente più utili sono:

- `PORT`: porta del server Flask, default `8081`
- `FLASK_DEBUG`: `1` per debug
- `SERVER_AUTO_SHUTDOWN_SECONDS`: spegne il server dopo N secondi, se impostato
- `HF_TOKEN` o `HUGGINGFACE_HUB_TOKEN`: token Hugging Face, utile per modelli gated
- `FLUX_FILL_HF_HOME`: cache esterna e token per FLUX.1 Fill
- `FLUX_FILL_MODEL_ID`: modello FLUX Fill (default `black-forest-labs/FLUX.1-Fill-dev`)
- `Z_IMAGE_CHECKPOINT`: checkpoint usato da image generation e inpaint
- `Z_IMAGE_CLIP`
- `Z_IMAGE_VAE`
- `SAM2_PATH`: path alla copia locale di SAM2
- `SAM2_CHECKPOINT`: path diretto al checkpoint SAM2
- `SAM2_CHECKPOINT_DIR`: directory dove cercare checkpoint SAM2
- `SAM2_MODEL_CFG`: config YAML di SAM2
- `SAM2_DEVICE`: `auto`, `cuda`, `cpu`, ecc.
- `TRELLIS2_PATH`: path alla copia locale di TRELLIS.2
- `TRELLIS2_MODEL_ID`: modello Hugging Face da usare per 3D
- `TRELLIS2_DEVICE`: default `cuda`
- `TRELLIS2_CACHE_DIR`: cache locale per i pesi
- `TRELLIS2_LOCAL_SNAPSHOT`: snapshot locale da preferire
- `TRELLIS2_MAX_NUM_TOKENS`
- `TRELLIS2_DECIMATION_TARGET`
- `TRELLIS2_TEXTURE_SIZE`
- `TRELLIS2_SIMPLIFY_LIMIT`
- `TRELLIS2_REMESH`
- `TRELLIS2_EXTENSION_WEBP`

Puoi mettere queste variabili in un file `.env` nella root del progetto.

## Avvio

Avvia il server dentro il container, dalla root del progetto:

```bash
cd /app/Progetto-CG
python3 app.py
```

Oppure con le variabili d’ambiente già definite:

```bash
PORT=8081 FLASK_DEBUG=1 python3 app.py
```

Il server ascolta su `0.0.0.0`

## Esempi di uso con chiamate

### Generazione immagine

```bash
curl -X POST http://192.168.80.138:8081/generate-image \
  -H "Content-Type: application/json" \
  -d '{
  "session_id":"test",
  "prompt":"a blue cup, with blue handle"
  }'
```

### Segmentazione

```bash
curl -X POST http://localhost:8081/segment-image \
  -H "Content-Type: application/json" \
  -d '{
    "image_path": "/app/Progetto-CG/runs/test/image.png",
    "points": [{"x": 500, "y": 500, "label": 1}]
  }'
```

### Editing

```bash
curl -X POST http://localhost:8081/edit-image \
  -H "Content-Type: application/json" \
  -d '{
    "image_path": "/app/Progetto-CG/runs/test/image.png",
    "mask_path": "/app/Progetto-CG/runs/test/mask.png",
    "prompt": "black handle, mantain the same siza and shape as in the original image"
  }'
```

### Generazione 3D

```bash
curl -X POST http://localhost:8081/generate-3d \
  -H "Content-Type: application/json" \
  -d '{
    "image_path": "/app/Progetto-CG/runs/test/image.png",
  }'
```


### Qualità TRELLIS.2

`TRELLIS2_SHAPE_STEPS` e `TRELLIS2_TEXTURE_STEPS` controllano i passi di sampling per geometria e materiali (default 12, intervallo 1–100). Il profilo di confronto impostato nella `.env` usa 20 passi per entrambe le fasi, `TRELLIS2_DECIMATION_TARGET=1000000` e `TRELLIS2_TEXTURE_SIZE=4096`, mantenendo `1024_cascade`. Questi valori aumentano tempi e dimensioni del GLB; la texture 4096 aumenta anche la memoria richiesta durante il baking. La qualità visiva va confrontata sulla stessa immagine di input: più triangoli e pixel non correggono automaticamente errori di forma o cuciture. Riavviare Flask dopo ogni modifica alla `.env`.
