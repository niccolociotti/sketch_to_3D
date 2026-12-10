# Sketch to 3D · Creazione di oggetti in realtà mista

Con un Meta Quest 3 si può disegnare la sagoma di una lampada su un foglio virtuale oppure tracciarne base, stelo e paralume direttamente nello spazio. **Sketch to 3D** porta entrambi i disegni fino a un modello che si può afferrare, ruotare e osservare nell’ambiente reale. La differenza è nel modo in cui si definisce la forma: il primo percorso interpreta un’immagine, il secondo ricostruisce una superficie dalle coordinate dei tratti.

## 1. Da sketch e testo al modello 3D

Lo sketch può provenire dal foglio virtuale o da una vista del disegno spaziale acquisita dalla camera di Unity. In entrambi i casi **SDXL** riceve una descrizione testuale e **ControlNet Scribble** usa i tratti bidimensionali per guidare la composizione. L’utente può confrontare le ultime quattro immagini generate e scegliere quale usare.

Prima della generazione 3D è possibile intervenire su un dettaglio: per esempio, selezionare il manico di una tazza con **SAM2** e chiederne la ricolorazione con **FLUX Fill**. **TRELLIS.2** genera quindi un nuovo modello dall’immagine scelta. Una modifica all’immagine non garantisce che la geometria del modello precedente rimanga invariata.

| Sketch e anteprima dell’immagine | Modello generato dall’immagine |
|:---:|:---:|
| ![Sagoma della lampada disegnata in realtà mista e immagine generata visibile nel pannello Unity](docs/images/lampada-immagine.jpg) | ![Lampada tridimensionale con base in legno e paralume chiaro visualizzata accanto al controller](docs/images/lampada-3d.jpg) |

## 2. Dalle curve nello spazio alla mesh texturizzata

In questo percorso il sistema conserva le coordinate 3D dei tratti. Le forme geometriche, lo *snap* e le guide di allineamento aiutano a costruire sezioni, raccordare curve e posizionare elementi anche su piani diversi.

**NeuralSketch2Surf** stima il volume dell’oggetto dalle curve; Marching Cubes ne estrae la mesh. L’utente può regolarizzare la superficie scegliendo il compromesso tra levigatezza e aderenza ai tratti. Per definire l’aspetto, il sistema estrae i contorni da una vista della mesh e li usa insieme al prompt per generare un’immagine di riferimento. Una volta approvata l’anteprima, **Hunyuan3D-Paint 2.1** texturizza la geometria già ricostruita.

| Mesh appena ricostruita | Modello dopo la texturizzazione |
|:---:|:---:|
| ![Mesh della lampada prima dello smoothing, con le irregolarità visibili sul paralume](docs/images/lampada-mesh.jpg) | ![Schizzo spaziale, pannello con il riferimento visivo e lampada texturizzata nella stessa scena](docs/images/lampada-texture.jpg) |

## Come comunicano visore e server

Il client **Unity** acquisisce disegno, prompt e selezioni. Invia le richieste al backend **Python/Flask** tramite API REST e recupera i risultati per mostrarli nella scena. Le elaborazioni generative vengono eseguite sul server; il visore gestisce disegno, anteprime e manipolazione.

| Operazione | Rotte principali |
|---|---|
| Generare un’immagine da sketch e testo | `POST /sketch-to-2d` |
| Selezionare e modificare una regione | `POST /segment-image` · `POST /edit-image-flux` |
| Generare il modello dall’immagine | `POST /generate-3d` |
| Ricostruire e regolarizzare la mesh | `POST /sketch-3d-to-mesh` · `POST /smooth-sketch-mesh` |
| Texturizzare la mesh | `POST /texture-sketch-mesh` |

## Cosa mostrano le prove

Le prove qualitative su una **tazza** e una **lampada da tavolo** documentano entrambi i percorsi, dal disegno alla manipolazione del modello. Nel primo, una singola immagine lascia indeterminate la profondità e le superfici nascoste. Nel secondo, le curve danno riferimenti spaziali espliciti, ma tratti radi possono lasciare lacune nelle pareti e parti ravvicinate possono risultare unite. La levigatura attenua le irregolarità superficiali senza garantire il recupero di un’apertura persa.

## Origine del progetto

Tesi magistrale di **Niccolò Ciotti**, Ingegneria Informatica e dell’Automazione, Università Politecnica delle Marche, A.A. 2025–2026.

Il lavoro riprende [Image-to-3D Refinement](https://github.com/niccolociotti/image-to-3d-refinement) e [Sketch-to-3D SDXL-TRELLIS.2](https://github.com/Sobnt/sketch-to-3d-sdxl-trellis2). Il contributo della tesi è riunire i due modi di lavorare nello stesso ambiente immersivo e collegare il disegno spaziale assistito alla [ricostruzione della superficie](https://github.com/Hongsheng-Y/NeuralSketch2Surf) e alla [texturizzazione guidata da un riferimento](https://github.com/Tencent-Hunyuan/Hunyuan3D-2.1).
