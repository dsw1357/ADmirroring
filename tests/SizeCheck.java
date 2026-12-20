import com.genymobile.scrcpy.device.Size;
public class SizeCheck {
  public static void main(String[] a){
    int[][] devices={{1080,2400},{2400,1080},{1440,3200},{3200,1440},{1080,1920},{1920,1080},{720,1600},{1600,720},{1080,2520},{2520,1080},{1812,2176},{2176,1812}};
    int[] limits={0,1920,1680,1280,720};
    for(int[] d:devices) for(int l:limits){
      Size s=new Size(d[0],d[1]).limit(l).round8();
      if(!s.isMultipleOf8()||s.getMax()>Math.max(d[0],d[1])||l!=0&&s.getMax()>l||Math.abs((double)s.getWidth()/s.getHeight()-(double)d[0]/d[1])>.035)throw new AssertionError(d[0]+"x"+d[1]+" "+l+" => "+s);
      if(l==1920)System.out.println(d[0]+"x"+d[1]+" -> "+s);
    }
    System.out.println("PASS "+(devices.length*limits.length)+" actual Size.limit().round8() cases");
  }
}
