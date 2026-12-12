namespace ClubPortableLinker;

partial class Form1
{
    /// <summary>
    ///  Required designer variable.
    /// </summary>
    private System.ComponentModel.IContainer components = null;

    /// <summary>
    ///  Clean up any resources being used.
    /// </summary>
    /// <param name="disposing">true if managed resources should be disposed; otherwise, false.</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing && (components != null))
        {
            components.Dispose();
        }
        base.Dispose(disposing);
    }

    #region Windows Form Designer generated code

    /// <summary>
    ///  Required method for Designer support - do not modify
    ///  the contents of this method with the code editor.
    /// </summary>
    private void InitializeComponent()
    {
        components = new System.ComponentModel.Container();
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(1380, 870);
        // Минимум по ТЗ макета v3 (1280×860): на меньшем окне карточки первого экрана
        // не помещаются без прокрутки, а поля сжимаются до нечитаемых 80px.
        // 860 по высоте было заявленным минимумом, но интерфейс в него не влезал: карточке
        // «Безопасные действия» доставалось 52 px на два ряда кнопок, и ряд выходил за её
        // границы (замер визуального теста на всех трёх размерах). 920 — высота, при которой
        // все карточки вкладки ② помещаются целиком.
        MinimumSize = new Size(1280, 920);
        Text = "Club Portable Linker";
    }

    #endregion
}
