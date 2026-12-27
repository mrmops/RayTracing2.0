using System.Windows.Forms;
using RayTracing2._0.ui_components;

namespace RayTracing2._0
{
    partial class Form1
    {
        /// <summary>
        /// Required designer variable.
        /// </summary>
        private System.ComponentModel.IContainer components = null;

        /// <summary>
        /// Clean up any resources being used.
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
        /// Required method for Designer support - do not modify
        /// the contents of this method with the code editor.
        /// </summary>
        private void InitializeComponent()
        {
            pictureBox = new System.Windows.Forms.PictureBox();
            panel1 = new System.Windows.Forms.Panel();
            label1 = new System.Windows.Forms.Label();
            ((System.ComponentModel.ISupportInitialize)pictureBox).BeginInit();
            SuspendLayout();
            // 
            // pictureBox
            // 
            // pictureBox.BackColor = System.Drawing.SystemColors.ActiveCaption;
            // pictureBox.Dock = System.Windows.Forms.DockStyle.Fill;
            // pictureBox.Location = new System.Drawing.Point(0, 0);
            // pictureBox.Margin = new System.Windows.Forms.Padding(4, 3, 4, 3);
            // pictureBox.Name = "pictureBox";
            // pictureBox.Size = new System.Drawing.Size(1161, 652);
            // pictureBox.TabIndex = 0;
            // pictureBox.TabStop = false;
            // pictureBox.Click += pictureBox_Click;
            //
            // 
            //
            
            _vulkanPanel = new VulkanRenderPanel();
            _vulkanPanel.Dock = DockStyle.Fill;
            this.Controls.Add(_vulkanPanel);
            
            // 
            // panel1
            // 
            panel1.Location = new System.Drawing.Point(0, 0);
            panel1.Name = "panel1";
            panel1.Size = new System.Drawing.Size(200, 100);
            panel1.TabIndex = 0;
            // 
            // label1
            // 
            label1.Anchor = System.Windows.Forms.AnchorStyles.Bottom | System.Windows.Forms.AnchorStyles.Left;
            label1.AutoSize = true;
            label1.Location = new System.Drawing.Point(12, 628);
            label1.Name = "label1";
            label1.Size = new System.Drawing.Size(38, 15);
            label1.TabIndex = 1;
            label1.Text = "label1";
            label1.TextAlign = System.Drawing.ContentAlignment.BottomRight;
            label1.Click += label1_Click;
            // 
            // Form1
            // 
            AutoScaleDimensions = new System.Drawing.SizeF(7F, 15F);
            AutoScaleMode = System.Windows.Forms.AutoScaleMode.Font;
            BackColor = System.Drawing.SystemColors.Control;
            ClientSize = new System.Drawing.Size(1161, 652);
            Controls.Add(label1);
            Controls.Add(pictureBox);
            Location = new System.Drawing.Point(15, 15);
            Margin = new System.Windows.Forms.Padding(4, 3, 4, 3);
            Name = "Form1";
            ((System.ComponentModel.ISupportInitialize)pictureBox).EndInit();
            ResumeLayout(false);
            PerformLayout();
        }

        private System.Windows.Forms.Panel panel1;

        private System.Windows.Forms.PictureBox pictureBox;

        #endregion

        private System.Windows.Forms.Label label1;
        
        private  VulkanRenderPanel _vulkanPanel;
    }
}