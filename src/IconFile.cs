using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace BatToExe
{
    internal static class IconFile
    {
        private static readonly int[] Sizes = { 16, 24, 32, 48, 64, 128, 256 };

        // Copies an .ico file, or turns a picture into one.
        internal static void Prepare(string source, string target)
        {
            source = source.Trim('"');
            if (!File.Exists(source)) throw new ConversionException("Icon not found: " + source);
            if (Path.GetExtension(source).Equals(".ico", StringComparison.OrdinalIgnoreCase))
            {
                byte[] bytes = File.ReadAllBytes(source);
                if (bytes.Length < 22 || bytes[0] != 0 || bytes[1] != 0 || bytes[2] != 1 || bytes[3] != 0)
                    throw new ConversionException("This is not a valid .ico file: " + source);
                File.WriteAllBytes(target, bytes);
                return;
            }
            try
            {
                using (var picture = new Bitmap(source)) Write(picture, target);
            }
            catch (ArgumentException)
            {
                throw new ConversionException("The icon must be an .ico, .png, .jpg, .bmp or .gif file: " + source);
            }
        }

        private static void Write(Image picture, string target)
        {
            var images = new List<byte[]>();
            foreach (int size in Sizes)
            {
                using (var canvas = new Bitmap(size, size, PixelFormat.Format32bppArgb))
                using (Graphics graphics = Graphics.FromImage(canvas))
                using (var memory = new MemoryStream())
                {
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    float scale = Math.Min((float)size / picture.Width, (float)size / picture.Height);
                    float width = picture.Width * scale, height = picture.Height * scale;
                    graphics.DrawImage(picture, (size - width) / 2, (size - height) / 2, width, height);
                    canvas.Save(memory, ImageFormat.Png);
                    images.Add(memory.ToArray());
                }
            }
            using (var writer = new BinaryWriter(new FileStream(target, FileMode.Create)))
            {
                writer.Write((ushort)0);
                writer.Write((ushort)1);
                writer.Write((ushort)Sizes.Length);
                int offset = 6 + 16 * Sizes.Length;
                for (int i = 0; i < Sizes.Length; i++)
                {
                    byte side = (byte)(Sizes[i] == 256 ? 0 : Sizes[i]); // 0 means 256 in the icon format.
                    writer.Write(side);
                    writer.Write(side);
                    writer.Write((ushort)0);
                    writer.Write((ushort)1);
                    writer.Write((ushort)32);
                    writer.Write(images[i].Length);
                    writer.Write(offset);
                    offset += images[i].Length;
                }
                foreach (byte[] image in images) writer.Write(image);
            }
        }
    }
}
