No snowy grass
==============

Minimal resource pack for Minecraft 1.21.1.

What it changes:
* block/grass_block_snow uses the normal block/grass_block model, so grass
  under snow keeps its green side instead of the white snow-covered side.
* The thin snow layer models snow_height2..snow_height14 are replaced by an
  empty model. Snow layers therefore render invisible and the green grass
  underneath is visible. Their collision and breaking behaviour is unchanged.

Full snow blocks (minecraft:snow_block) and weather particles are untouched.
