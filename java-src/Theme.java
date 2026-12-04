import javax.swing.*;
import javax.swing.border.EmptyBorder;
import javax.swing.plaf.basic.BasicComboBoxUI;
import javax.swing.plaf.basic.BasicScrollBarUI;
import java.awt.*;
import java.awt.geom.RoundRectangle2D;

/** 深色扁平主题：统一配色、字体与自绘控件。 */
final class Theme {
    static final Color BG = new Color(0x0B1220);
    static final Color HEADER = new Color(0x0F172A);
    static final Color CARD = new Color(0x141F35);
    static final Color CARD_ALT = new Color(0x18253E);
    static final Color BORDER = new Color(0x22304D);
    static final Color TEXT = new Color(0xE2E8F0);
    static final Color MUTED = new Color(0x8FA3BF);
    static final Color ACCENT = new Color(0x38BDF8);
    static final Color ACCENT_DARK = new Color(0x0EA5E9);
    static final Color OK = new Color(0x34D399);
    static final Color WARN = new Color(0xFBBF24);
    static final Color ERR = new Color(0xF87171);
    static final Color SELECT = new Color(0x1E3A5F);

    static final Font FONT = new Font("Microsoft YaHei UI", Font.PLAIN, 13);
    static final Font FONT_SMALL = new Font("Microsoft YaHei UI", Font.PLAIN, 12);
    static final Font FONT_BOLD = new Font("Microsoft YaHei UI", Font.BOLD, 13);
    static final Font FONT_H1 = new Font("Microsoft YaHei UI", Font.BOLD, 15);
    static final Font FONT_TITLE = new Font("Microsoft YaHei UI", Font.BOLD, 22);
    static final Font FONT_NUM = new Font("Segoe UI", Font.BOLD, 22);
    static final Font MONO = new Font("Consolas", Font.PLAIN, 12);

    private Theme() {}

    static JLabel label(String text, Color color, Font font) {
        JLabel label = new JLabel(text);
        label.setForeground(color);
        label.setFont(font);
        return label;
    }

    static void styleScroll(JScrollPane pane) {
        pane.setBorder(null);
        pane.setOpaque(false);
        pane.getViewport().setOpaque(false);
        pane.getVerticalScrollBar().setUI(new BasicScrollBarUI() {
            @Override protected JButton createDecreaseButton(int orientation) { return zero(); }
            @Override protected JButton createIncreaseButton(int orientation) { return zero(); }
            private JButton zero() {
                JButton b = new JButton();
                Dimension d = new Dimension(0, 0);
                b.setPreferredSize(d);
                b.setMinimumSize(d);
                b.setMaximumSize(d);
                return b;
            }
            @Override protected void paintTrack(Graphics g, JComponent c, Rectangle r) {
                g.setColor(Theme.CARD);
                g.fillRect(r.x, r.y, r.width, r.height);
            }
            @Override protected void paintThumb(Graphics g, JComponent c, Rectangle r) {
                if (r.isEmpty() || !c.isEnabled()) return;
                Graphics2D g2 = (Graphics2D) g.create();
                g2.setRenderingHint(RenderingHints.KEY_ANTIALIASING, RenderingHints.VALUE_ANTIALIAS_ON);
                g2.setColor(new Color(0x3A5378));
                g2.fillRoundRect(r.x + 2, r.y + 2, Math.max(4, r.width - 4),
                        Math.max(4, r.height - 4), 6, 6);
                g2.dispose();
            }
        });
        pane.getVerticalScrollBar().setUnitIncrement(18);
    }
}

/** 圆角卡片，带轻微阴影与描边。 */
class RoundPanel extends JPanel {
    private final int radius;

    RoundPanel(LayoutManager layout, int radius) {
        super(layout);
        this.radius = radius;
        setOpaque(false);
    }

    @Override protected void paintComponent(Graphics g) {
        Graphics2D g2 = (Graphics2D) g.create();
        g2.setRenderingHint(RenderingHints.KEY_ANTIALIASING, RenderingHints.VALUE_ANTIALIAS_ON);
        g2.setColor(new Color(0, 0, 0, 55));
        g2.fillRoundRect(3, 4, Math.max(0, getWidth() - 7), Math.max(0, getHeight() - 7), radius, radius);
        g2.setColor(Theme.CARD);
        g2.fillRoundRect(0, 0, Math.max(0, getWidth() - 5), Math.max(0, getHeight() - 5), radius, radius);
        g2.setColor(Theme.BORDER);
        g2.drawRoundRect(0, 0, Math.max(0, getWidth() - 6), Math.max(0, getHeight() - 6), radius, radius);
        g2.dispose();
        super.paintComponent(g);
    }
}

/** 扁平按钮：圆角、悬停/按下变色、禁用半透明。 */
class FlatButton extends JButton {
    private Color base;

    FlatButton(String text, Color base) {
        super(text);
        this.base = base;
        setForeground(Color.WHITE);
        setFont(Theme.FONT_BOLD);
        setContentAreaFilled(false);
        setBorderPainted(false);
        setFocusPainted(false);
        setOpaque(false);
        setCursor(new Cursor(Cursor.HAND_CURSOR));
        setBorder(new EmptyBorder(8, 16, 8, 16));
    }

    void setBase(Color color) {
        this.base = color;
        repaint();
    }

    @Override protected void paintComponent(Graphics g) {
        Graphics2D g2 = (Graphics2D) g.create();
        g2.setRenderingHint(RenderingHints.KEY_ANTIALIASING, RenderingHints.VALUE_ANTIALIAS_ON);
        Color fill;
        if (!isEnabled()) {
            fill = new Color(base.getRed(), base.getGreen(), base.getBlue(), 70);
        } else if (getModel().isPressed()) {
            fill = base.darker();
        } else if (getModel().isRollover()) {
            fill = base.brighter();
        } else {
            fill = base;
        }
        g2.setColor(fill);
        g2.fill(new RoundRectangle2D.Float(0, 0, getWidth(), getHeight(), 12, 12));
        g2.dispose();
        super.paintComponent(g);
    }
}

/** 圆角输入框。 */
class FlatField extends JTextField {
    FlatField() {
        setOpaque(false);
        setForeground(Theme.TEXT);
        setCaretColor(Theme.ACCENT);
        setFont(Theme.FONT);
        setBorder(new EmptyBorder(7, 11, 7, 11));
        setSelectionColor(Theme.SELECT);
        setSelectedTextColor(Color.WHITE);
    }

    @Override protected void paintComponent(Graphics g) {
        paintFieldBackground(this, g);
        super.paintComponent(g);
    }

    static void paintFieldBackground(JComponent field, Graphics g) {
        Graphics2D g2 = (Graphics2D) g.create();
        g2.setRenderingHint(RenderingHints.KEY_ANTIALIASING, RenderingHints.VALUE_ANTIALIAS_ON);
        g2.setColor(field.isEnabled() ? Theme.CARD_ALT : new Color(0x101A2C));
        g2.fillRoundRect(0, 0, field.getWidth() - 1, field.getHeight() - 1, 10, 10);
        g2.setColor(field.hasFocus() ? Theme.ACCENT : Theme.BORDER);
        g2.drawRoundRect(0, 0, field.getWidth() - 1, field.getHeight() - 1, 10, 10);
        g2.dispose();
    }
}

/** 密码输入框，样式与 FlatField 一致。 */
class FlatPasswordField extends JPasswordField {
    FlatPasswordField() {
        setOpaque(false);
        setForeground(Theme.TEXT);
        setCaretColor(Theme.ACCENT);
        setFont(Theme.FONT);
        setBorder(new EmptyBorder(7, 11, 7, 11));
        setSelectionColor(Theme.SELECT);
        setSelectedTextColor(Color.WHITE);
        setEchoChar('\u25CF');
    }

    @Override protected void paintComponent(Graphics g) {
        FlatField.paintFieldBackground(this, g);
        super.paintComponent(g);
    }
}

/** 深色下拉框。 */
class FlatCombo extends JComboBox<String> {
    FlatCombo() {
        setFont(Theme.FONT);
        setForeground(Theme.TEXT);
        setBackground(Theme.CARD_ALT);
        setBorder(new EmptyBorder(3, 8, 3, 6));
        setFocusable(false);
        setUI(new BasicComboBoxUI() {
            @Override protected JButton createArrowButton() {
                JButton button = new JButton() {
                    @Override protected void paintComponent(Graphics g) {
                        Graphics2D g2 = (Graphics2D) g.create();
                        g2.setRenderingHint(RenderingHints.KEY_ANTIALIASING,
                                RenderingHints.VALUE_ANTIALIAS_ON);
                        g2.setColor(Theme.MUTED);
                        int w = 8;
                        int h = 5;
                        int x = (getWidth() - w) / 2;
                        int y = (getHeight() - h) / 2;
                        g2.fillPolygon(new int[]{x, x + w, x + w / 2},
                                new int[]{y, y, y + h}, 3);
                        g2.dispose();
                    }
                };
                button.setBorderPainted(false);
                button.setContentAreaFilled(false);
                button.setFocusPainted(false);
                button.setPreferredSize(new Dimension(22, 18));
                return button;
            }

            @Override public void paintCurrentValue(Graphics g, Rectangle bounds,
                    boolean hasFocus) {
                ListCellRenderer<Object> renderer = comboBox.getRenderer();
                Component component = renderer.getListCellRendererComponent(
                        listBox, comboBox.getSelectedItem(), -1, false, false);
                if (component instanceof JComponent) {
                    ((JComponent) component).setOpaque(true);
                }
                component.setFont(comboBox.getFont());
                component.setBackground(Theme.CARD_ALT);
                component.setForeground(Theme.TEXT);
                g.setColor(Theme.CARD_ALT);
                g.fillRect(bounds.x, bounds.y, bounds.width, bounds.height);
                component.setBounds(bounds);
                component.paint(g);
            }
        });
        setRenderer(new DefaultListCellRenderer() {
            @Override public Component getListCellRendererComponent(JList<?> list, Object value,
                    int index, boolean selected, boolean focus) {
                JLabel label = (JLabel) super.getListCellRendererComponent(
                        list, value, index, selected, focus);
                label.setBorder(new EmptyBorder(6, 8, 6, 8));
                label.setFont(Theme.FONT);
                label.setBackground(selected ? Theme.ACCENT_DARK : Theme.CARD_ALT);
                label.setForeground(selected ? Color.WHITE : Theme.TEXT);
                return label;
            }
        });
    }
}

/** 扁平进度条。 */
class FlatProgress extends JComponent {
    private int done;
    private int total;

    FlatProgress() {
        setPreferredSize(new Dimension(200, 10));
        setMinimumSize(new Dimension(80, 10));
    }

    void setProgress(int done, int total) {
        this.done = done;
        this.total = total;
        repaint();
    }

    @Override protected void paintComponent(Graphics g) {
        Graphics2D g2 = (Graphics2D) g.create();
        g2.setRenderingHint(RenderingHints.KEY_ANTIALIASING, RenderingHints.VALUE_ANTIALIAS_ON);
        int w = getWidth();
        int h = getHeight();
        g2.setColor(new Color(0x1B2942));
        g2.fillRoundRect(0, 0, w, h, h, h);
        if (total > 0) {
            int width = (int) Math.round(w * Math.min(1.0, (double) done / total));
            if (width > 0) {
                g2.setColor(Theme.ACCENT);
                g2.fillRoundRect(0, 0, Math.max(width, h), h, h, h);
            }
        }
        g2.dispose();
    }
}

/** 统计卡片。 */
class StatCard extends RoundPanel {
    private final JLabel valueLabel;

    StatCard(String title) {
        super(new BorderLayout(), 14);
        setBorder(new EmptyBorder(10, 14, 10, 14));
        add(Theme.label(title, Theme.MUTED, Theme.FONT_SMALL), BorderLayout.NORTH);
        valueLabel = Theme.label("0", Theme.TEXT, Theme.FONT_NUM);
        add(valueLabel, BorderLayout.CENTER);
    }

    void setValue(int value) {
        valueLabel.setText(String.valueOf(value));
    }

    void setAccent(Color color) {
        valueLabel.setForeground(color);
    }
}
