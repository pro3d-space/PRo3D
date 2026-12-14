# Layered OPCs

Goal: OPCs with multiple texture layers can be visualized, its pixel information can be blended and mapped using a transfer function. The (surface) properties can be saved and reloaded from scene files.

Approach:
 - import of OPC data
 - changing visualization properties
 - save/load of scenes containing layered opcs

Out-of-scope:
 - Multitextured OBJs

Data needed: OPC with layers, e.g. Dimorphos, HeraV3.

Test needs to be done manually, by importing multilayer opcs:
 - [ ] Import OPC, surface gets visible
    ![](./images/layers1.png)
    ![](./images/layers2.png)
 - [ ] Select Surface, surface properties get visible
    ![](./images/layers3.png)
 - [ ] Change visualization properties, change properties and check result visually
    * check whether *all* layers are available as primary texture

    ![](./images/layers4.png)
    Check whether they match the layers in opcx.json file:

    ![](./images/layers4_1.png)
    * perform blending, choose a color map and check wether two layers can be visualizated properly
    * for a multi-channel EXR layer (e.g. Normal or Gravity), switch *Primary Texture Channel* between 0, 1 and 2 (only the indices the layer has are offered): the surface changes; do the same with *Secondary Texture Channel* and the Ramp transfer function. For a single-channel or DDS/TIFF layer (e.g. the albedo texture) the drop-down shows `-` and is greyed out ([Texture Channels](../TextureChannels.md))

    ![](./images/layers5.png)
 - [ ] Save the scene
 - [ ] Check whether the visualization properties appear as tested befor saving, including the selected texture channels.