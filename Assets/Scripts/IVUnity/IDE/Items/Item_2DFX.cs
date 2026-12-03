using System.Globalization;
using RageLib.Models.Resource;
using UnityEngine;

public class Item_2DFX : IDE_Item
{
    public string ModelName { get; private set; }
    public DrawableLight Light { get; private set; }

    public override void Read(ref LineParser parser) { }

    internal void ReadLight(string line)
    {
        var fields = line.Split(',');
        if (fields.Length < 42 || !byte.TryParse(fields[9].Trim(), out byte type) || type is not (1 or 2))
            return;

        float Number(int i) => float.Parse(fields[i], CultureInfo.InvariantCulture);
        byte Channel(int i) => byte.Parse(fields[i], CultureInfo.InvariantCulture);
        Light = new DrawableLight(
            new Vector3(Number(1), Number(2), Number(3)),
            new Vector3(Number(32), Number(33), Number(34)),
            new Color32(Channel(10), Channel(11), Channel(12), 255),
            Number(31), Number(27), Number(18), Number(25), Number(26),
            uint.Parse(fields[24], CultureInfo.InvariantCulture), type, Number(41), Number(39),
            int.Parse(fields[38], CultureInfo.InvariantCulture));
        ModelName = fields[0].Trim();
    }
}
